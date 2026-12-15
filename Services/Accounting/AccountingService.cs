using Dana.Data;
using Dana.Models;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Dana.Services.Accounting;

/// <summary>Contabilidad: plan de cuentas, asientos de diario (partida doble) y reportes
/// (libro mayor, balance de comprobación y estados financieros).</summary>
public class AccountingService
{
    private readonly IRepository<Account> _accounts;
    private readonly IRepository<JournalEntry> _entries;
    private readonly IRepository<PaymentPlan> _plans;
    private readonly IRepository<Company> _companies;
    private readonly IRepository<Contact> _contacts;
    private readonly IRepository<ElectronicInvoice> _invoices;
    private readonly IRepository<PaymentLink> _links;
    private readonly IRepository<AccountingPeriod> _periods;
    private readonly SettingsService _settings;
    private readonly ILogger<AccountingService> _logger;

    /// <summary>Serializa el registro dentro de esta instancia. Entre instancias la garantía es el índice único del número.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private const int MaxAttempts = 50;

    public AccountingService(IRepository<Account> accounts, IRepository<JournalEntry> entries,
        IRepository<PaymentPlan> plans, IRepository<Company> companies, IRepository<Contact> contacts,
        IRepository<ElectronicInvoice> invoices, IRepository<PaymentLink> links, IRepository<AccountingPeriod> periods,
        SettingsService settings, ILogger<AccountingService> logger)
    {
        _accounts = accounts;
        _entries = entries;
        _plans = plans;
        _companies = companies;
        _contacts = contacts;
        _invoices = invoices;
        _links = links;
        _periods = periods;
        _settings = settings;
        _logger = logger;
    }

    // ---------- Índices (integridad sin transacciones) ----------

    /// <summary>Índices que hacen cumplir la numeración y la unicidad de documentos. Cada uno se crea por separado:
    /// un dato antiguo duplicado impide solo su índice, no los demás.</summary>
    public async Task EnsureIndexesAsync()
    {
        await TryIndexAsync("uq_number", () => _entries.Collection.Indexes.CreateOneAsync(new CreateIndexModel<JournalEntry>(
            Builders<JournalEntry>.IndexKeys.Ascending(e => e.Number),
            new CreateIndexOptions<JournalEntry> { Name = "uq_number", Unique = true, PartialFilterExpression = Builders<JournalEntry>.Filter.Gt(e => e.Number, 0) })));

        // Un documento se contabiliza una sola vez, salvo que su asiento haya sido revertido.
        await TryIndexAsync("uq_source", () => _entries.Collection.Indexes.CreateOneAsync(new CreateIndexModel<JournalEntry>(
            Builders<JournalEntry>.IndexKeys.Ascending(e => e.Source).Ascending(e => e.SourceId),
            new CreateIndexOptions<JournalEntry>
            {
                Name = "uq_source", Unique = true,
                PartialFilterExpression = Builders<JournalEntry>.Filter.And(
                    Builders<JournalEntry>.Filter.Eq(e => e.Status, "posted"),
                    Builders<JournalEntry>.Filter.Eq(e => e.IsReversed, false),
                    Builders<JournalEntry>.Filter.Type(e => e.SourceId, BsonType.String)),
            })));

        await TryIndexAsync("uq_period", () => _periods.Collection.Indexes.CreateOneAsync(new CreateIndexModel<AccountingPeriod>(
            Builders<AccountingPeriod>.IndexKeys.Ascending(p => p.Year).Ascending(p => p.Month),
            new CreateIndexOptions<AccountingPeriod> { Name = "uq_period", Unique = true })));
    }

    private async Task TryIndexAsync(string name, Func<Task> create)
    {
        try { await create(); }
        catch (Exception ex) { _logger.LogError(ex, "No se pudo crear el índice contable {Indice}. Revise si hay documentos duplicados.", name); }
    }

    // ---------- Plan de cuentas ----------

    public Task<List<Account>> GetAccountsAsync() => _accounts.GetAllAsync();
    public Task<Account?> GetAccountAsync(string? id) => _accounts.GetByIdAsync(id);

    /// <summary>Cuentas de detalle activas, ordenadas por código (para los selectores de asiento).</summary>
    public async Task<List<Account>> GetPostableAsync() =>
        (await _accounts.GetAllAsync()).Where(a => a.IsPostable && a.IsActive).OrderBy(a => a.Code).ToList();

    public async Task<(bool Ok, string? Error)> SaveAccountAsync(Account account, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        account.Code = account.Code.Trim();
        account.Name = account.Name.Trim();
        if (string.IsNullOrWhiteSpace(account.Code)) return (false, "El código de la cuenta es obligatorio.");
        if (string.IsNullOrWhiteSpace(account.Name)) return (false, "El nombre de la cuenta es obligatorio.");

        var all = await _accounts.GetAllAsync();
        if (all.Any(a => a.Code == account.Code && a.Id != account.Id))
            return (false, $"Ya existe una cuenta con el código {account.Code}.");

        // Un asiento guarda el código, el tipo y la condición de movimiento de su cuenta: si ya la usa,
        // cambiarlos dejaría los saldos sin sentido. Se compara contra lo guardado, no contra lo recibido.
        if (account.Id is not null && await _accounts.GetByIdAsync(account.Id) is { } stored &&
            (stored.Code != account.Code || stored.Type != account.Type || stored.IsPostable != account.IsPostable))
        {
            var used = (await _entries.GetAllAsync()).Any(e => e.Lines.Any(l => l.AccountCode == stored.Code));
            if (used)
                return (false, $"La cuenta {stored.Code} ya tiene asientos: no se puede cambiar su código, tipo ni si acepta movimientos.");
        }

        account.UpdatedBy = actor.Name;
        if (account.Id is null)
        {
            account.CreatedBy = actor.Name;
            await _accounts.InsertAsync(account);
        }
        else await _accounts.UpdateAsync(account);
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> DeleteAccountAsync(string id, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        var acc = await _accounts.GetByIdAsync(id);
        if (acc is null) return (false, "Cuenta no encontrada.");
        var entries = await _entries.GetAllAsync();
        if (entries.Any(e => e.Status != "void" && e.Lines.Any(l => l.AccountCode == acc.Code)))
            return (false, "No se puede eliminar: la cuenta tiene movimientos. Desactívela en su lugar.");
        await _accounts.DeleteAsync(id);
        return (true, null);
    }

    /// <summary>Carga el catálogo base de Costa Rica si el plan de cuentas está vacío. Idempotente.</summary>
    public async Task<(int Created, string? Error)> SeedChartOfAccountsAsync(AccountingActor actor)
    {
        if (!actor.CanWrite) return (0, AccountingAccess.Denied);
        if ((await _accounts.CountAsync()) > 0) return (0, null);
        var n = 0;
        foreach (var (code, name, type, postable) in BaseChart)
        {
            await _accounts.InsertAsync(new Account { Code = code, Name = name, Type = type, IsPostable = postable, CreatedBy = actor.Name, UpdatedBy = actor.Name });
            n++;
        }
        return (n, null);
    }

    // ---------- Asientos de diario ----------

    public Task<List<JournalEntry>> GetEntriesAsync() => _entries.GetAllAsync();
    public Task<JournalEntry?> GetEntryAsync(string? id) => _entries.GetByIdAsync(id);

    /// <summary>Requisitos para registrar un asiento. Devuelve null si es válido.</summary>
    public static string? Validate(JournalEntry entry)
    {
        var lines = entry.Lines.Where(l => l.HasMovement).ToList();
        if (string.IsNullOrWhiteSpace(entry.Description)) return "El asiento necesita una descripción.";
        if (lines.Count < 2) return "El asiento debe tener al menos dos líneas con movimiento.";
        if (lines.Any(l => string.IsNullOrWhiteSpace(l.AccountCode))) return "Toda línea con movimiento debe tener una cuenta.";
        if (lines.Any(l => l.Debit < 0 || l.Credit < 0)) return "Los montos no pueden ser negativos.";
        if (lines.Any(l => l.Debit != 0 && l.Credit != 0)) return "Cada línea es débito o crédito, no ambos a la vez.";
        var debit = Math.Round(lines.Sum(l => l.Debit), 2);
        var credit = Math.Round(lines.Sum(l => l.Credit), 2);
        if (debit == 0) return "El asiento no tiene montos.";
        if (debit != credit) return $"El asiento no cuadra: débitos {debit:N2} ≠ créditos {credit:N2}.";
        return null;
    }

    public async Task<(bool Ok, string? Error)> SaveDraftAsync(JournalEntry entry, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        if (entry.Id is not null)
        {
            var current = await _entries.GetByIdAsync(entry.Id);
            if (current is not null && current.Status != "draft")
                return (false, "Solo se pueden editar asientos en borrador.");
        }
        await FillNamesAsync(entry);
        entry.Date = AccountingDates.Day(entry.Date);
        entry.UpdatedBy = actor.Name;
        entry.Status = "draft";
        entry.Number = 0;
        if (entry.Id is null)
        {
            entry.CreatedBy = actor.Name;
            await _entries.InsertAsync(entry);
            return (true, null);
        }
        // Condicionado: si otra persona lo registró mientras se editaba, el borrador no debe pisarlo.
        return await _entries.UpdateIfAsync(entry, e => e.Status == "draft") ? (true, null) : (false, "Solo se pueden editar asientos en borrador.");
    }

    /// <summary>Registra el asiento (lo hace definitivo): valida la partida doble, que sus cuentas acepten movimientos,
    /// que el periodo admita asientos, calcula importes locales y asigna consecutivo.</summary>
    public async Task<(bool Ok, string? Error)> PostAsync(string id, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        var entry = await _entries.GetByIdAsync(id);
        if (entry is null) return (false, "Asiento no encontrado.");
        if (entry.Status != "draft") return (false, "Solo se registran asientos en borrador.");

        var val = Validate(entry);
        if (val is not null) return (false, val);
        var bad = await UnusableAccountsAsync(entry.Lines.Where(l => l.HasMovement).Select(l => l.AccountCode));
        if (bad is not null) return (false, bad);
        var periodo = await PeriodErrorAsync(AccountingDates.Day(entry.Date), actor);
        if (periodo is not null) return (false, periodo);

        await FillNamesAsync(entry);
        entry.Lines = entry.Lines.Where(l => l.HasMovement).ToList();
        var local = await LocalCurrencyAsync();
        // Sin tipo de cambio propio, se sugiere el vigente (queda editable al registrar).
        if (!string.Equals(entry.Currency, local, StringComparison.OrdinalIgnoreCase) && entry.ExchangeRate is null)
            entry.ExchangeRate = (await _settings.GetAsync()).RateTo(local, entry.Currency);
        var sinTipo = ApplyLocal(entry, local);
        if (sinTipo is not null) return (false, sinTipo);

        entry.Date = AccountingDates.Day(entry.Date);
        entry.Status = "posted";
        entry.UpdatedBy = actor.Name;
        return await RegisterAsync(entry, actor);
    }

    /// <summary>Revierte un asiento registrado: crea otro con los débitos y créditos intercambiados y marca el original.
    /// El original no se borra ni se anula: ambos suman en los reportes y se compensan.</summary>
    public async Task<(bool Ok, string? Error, JournalEntry? Reversal)> ReverseAsync(string id, DateTime? date, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied, null);
        var orig = await _entries.GetByIdAsync(id);
        if (orig is null) return (false, "Asiento no encontrado.", null);
        if (orig.Status != "posted") return (false, "Solo se revierten asientos registrados.", null);
        if (orig.Source == "reversal") return (false, "Una reversión no se puede revertir.", null);
        if (orig.IsReversed) return (false, "El asiento ya fue revertido.", null);

        // Sin fecha: la del original si su periodo está abierto; si no, hoy.
        var origDia = AccountingDates.Day(orig.Date);
        var fecha = date is null
            ? (await PeriodStatusAsync(origDia) == PeriodStatuses.Open ? origDia : AccountingDates.Today())
            : AccountingDates.Day(date.Value);
        if (fecha < origDia) return (false, "La fecha de la reversión no puede ser anterior a la del asiento original.", null);
        var periodo = await PeriodErrorAsync(fecha, actor);
        if (periodo is not null) return (false, periodo, null);

        // Si el proceso se cortó después de crear la reversión, se completa la marca sin crear otra.
        var reversal = (await _entries.FindAsync(e => e.Source == "reversal" && e.SourceId == orig.Id && e.Status == "posted")).FirstOrDefault();
        if (reversal is null)
        {
            var local = await LocalCurrencyAsync();
            reversal = new JournalEntry
            {
                Source = "reversal", SourceId = orig.Id, ReversalOfId = orig.Id, Date = fecha, Currency = orig.Currency, ExchangeRate = orig.ExchangeRate,
                Description = $"Reversión del asiento N.º {orig.Number} · {orig.Description}", Reference = orig.Reference, Status = "posted",
                Lines = orig.Lines.Select(l =>
                {
                    var loc = Local(orig, l, local);
                    return new JournalLine
                    {
                        AccountCode = l.AccountCode, AccountName = l.AccountName, Description = l.Description,
                        Debit = l.Credit, Credit = l.Debit, LocalDebit = loc?.Credit ?? 0, LocalCredit = loc?.Debit ?? 0,
                    };
                }).ToList(),
                CreatedBy = actor.Name, UpdatedBy = actor.Name,
            };
            var val = Validate(reversal);
            if (val is not null) return (false, val, null);
            var (ok, error) = await RegisterAsync(reversal, actor);
            if (!ok) return (false, error, null);
        }

        orig.IsReversed = true;
        orig.ReversedById = reversal.Id;
        orig.UpdatedBy = actor.Name;
        await _entries.UpdateAsync(orig);
        return (true, null, reversal);
    }

    /// <summary>Asientos registrados en moneda extranjera que aún no tienen tipo de cambio (no entran en los saldos).</summary>
    public async Task<List<JournalEntry>> EntriesMissingRateAsync()
    {
        var local = await LocalCurrencyAsync();
        return (await _entries.FindAsync(e => e.Status == "posted"))
            .Where(e => e.ExchangeRate is null && !string.Equals(e.Currency, local, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => AccountingDates.Day(e.Date)).ThenBy(e => e.Number)
            .ToList();
    }

    /// <summary>Completa el tipo de cambio de un asiento registrado que no lo tiene, para que entre en los saldos.</summary>
    public async Task<(bool Ok, string? Error)> SetExchangeRateAsync(string id, decimal rate, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        if (rate <= 0) return (false, "El tipo de cambio debe ser mayor a cero.");
        var entry = await _entries.GetByIdAsync(id);
        if (entry is null) return (false, "Asiento no encontrado.");
        if (entry.Status != "posted") return (false, "Solo se completa el tipo de cambio de asientos registrados.");
        var local = await LocalCurrencyAsync();
        if (string.Equals(entry.Currency, local, StringComparison.OrdinalIgnoreCase)) return (false, "El asiento ya está en la moneda local.");
        if (entry.ExchangeRate is not null) return (false, "El asiento ya tiene tipo de cambio.");
        var periodo = await PeriodErrorAsync(AccountingDates.Day(entry.Date), actor);
        if (periodo is not null) return (false, periodo);

        entry.ExchangeRate = rate;
        var error = ApplyLocal(entry, local);
        if (error is not null) return (false, error);
        entry.UpdatedBy = actor.Name;
        await _entries.UpdateAsync(entry);
        return (true, null);
    }

    /// <summary>Borra un borrador. Un asiento registrado se revierte en vez de borrarse, para no perder el consecutivo ni el rastro.</summary>
    public async Task<(bool Ok, string? Error)> DeleteDraftAsync(string id, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        var entry = await _entries.GetByIdAsync(id);
        if (entry is null) return (false, "Asiento no encontrado.");
        if (entry.Status != "draft") return (false, "Solo se eliminan borradores: un asiento registrado se revierte, no se borra.");
        await _entries.DeleteAsync(id, actor.Name);
        return (true, null);
    }

    /// <summary>Único punto por el que se registra un asiento (manual, automático o reversión). Asigna el consecutivo
    /// máximo + 1 y guarda. Si el guardado choca con un índice único, vuelve a leer y reintenta: así dos registros a la vez
    /// nunca reciben el mismo número ni contabilizan dos veces el mismo documento. Si falla, el número no se consume.</summary>
    private async Task<(bool Ok, string? Error)> RegisterAsync(JournalEntry entry, AccountingActor actor)
    {
        var nuevo = entry.Id is null;
        for (var intento = 1; intento <= MaxAttempts; intento++)
        {
            await _gate.WaitAsync();
            try
            {
                entry.Number = await NextNumberAsync();
                if (nuevo)
                {
                    // Tras un choque el driver puede haber dejado un Id: se limpia para que el reintento sea otra inserción.
                    entry.Id = null;
                    await _entries.InsertAsync(entry);
                    return (true, null);
                }
                if (await _entries.UpdateIfAsync(entry, e => e.Status == "draft")) return (true, null);
                entry.Number = 0;
                return (false, "El asiento ya fue registrado.");
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                entry.Number = 0;
                // Si el documento de origen ya tiene asiento vigente, el choque es por documento: no hay nada que reintentar.
                if (entry.SourceId is not null && await IsPostedAsync(entry.Source, entry.SourceId)) return (false, YaContabilizado(entry.Source));
            }
            finally { _gate.Release(); }

            await Task.Delay(Random.Shared.Next(5, 50));
        }
        return (false, "No se pudo asignar el número del asiento: intente de nuevo. El asiento sigue en borrador.");
    }

    private static string YaContabilizado(string source) => source switch
    {
        "invoice" => "La factura ya está contabilizada.",
        "payment" => "El pago ya está contabilizado.",
        "reversal" => "El asiento ya fue revertido.",
        _ => "El asiento ya está contabilizado.",
    };

    /// <summary>Mayor consecutivo asignado, incluidos los borrados lógicos: un número nunca se reutiliza.</summary>
    private async Task<int> NextNumberAsync()
    {
        var last = await _entries.Collection.Find(Builders<JournalEntry>.Filter.Gt(e => e.Number, 0))
            .SortByDescending(e => e.Number).Limit(1).FirstOrDefaultAsync();
        return (last?.Number ?? 0) + 1;
    }

    private async Task FillNamesAsync(JournalEntry entry)
    {
        var byCode = (await _accounts.GetAllAsync()).ToDictionary(a => a.Code, a => a.Name);
        foreach (var l in entry.Lines)
            if (!string.IsNullOrWhiteSpace(l.AccountCode) && byCode.TryGetValue(l.AccountCode, out var name))
                l.AccountName = name;
    }

    // ---------- Reportes ----------

    /// <summary>Asientos registrados dentro del rango de fechas indicado.</summary>
    private async Task<List<JournalEntry>> PostedAsync(DateTime? from, DateTime? to)
    {
        var q = (await _entries.GetAllAsync()).Where(e => e.Status == "posted");
        if (from is not null) q = q.Where(e => AccountingDates.Day(e.Date) >= AccountingDates.Day(from.Value));
        if (to is not null) q = q.Where(e => AccountingDates.Day(e.Date) <= AccountingDates.Day(to.Value));
        return q.ToList();
    }

    public async Task<string> LocalCurrencyAsync() => (await _settings.GetAsync()).Accounting.LocalCurrency;

    /// <summary>Importes en moneda local de una línea, como los suman los reportes. Null = el asiento queda fuera de los saldos
    /// (moneda extranjera sin tipo de cambio). Un asiento anterior a la moneda local, sin importes locales, cuenta solo si ya está en ella.</summary>
    public static (decimal Debit, decimal Credit)? Local(JournalEntry e, JournalLine l, string local)
    {
        if (e.ExchangeRate is not null) return (l.LocalDebit, l.LocalCredit);
        if (string.Equals(e.Currency, local, StringComparison.OrdinalIgnoreCase)) return (l.Debit, l.Credit);
        return null;
    }

    /// <summary>Calcula los importes locales de un asiento que se registra. En la moneda local el tipo de cambio es 1.
    /// Redondea cada línea a centavos y, si por redondeo débitos y créditos locales no cuadran, ajusta la línea de mayor importe
    /// del lado con menor total. Devuelve el motivo si no se puede convertir.</summary>
    public static string? ApplyLocal(JournalEntry e, string local)
    {
        if (string.Equals(e.Currency, local, StringComparison.OrdinalIgnoreCase)) e.ExchangeRate = 1m;
        else if (e.ExchangeRate is not > 0) return $"Falta el tipo de cambio de {e.Currency}: no se puede convertir el asiento a {local}.";
        var rate = e.ExchangeRate!.Value;

        foreach (var l in e.Lines)
        {
            l.LocalDebit = Math.Round(l.Debit * rate, 2, MidpointRounding.AwayFromZero);
            l.LocalCredit = Math.Round(l.Credit * rate, 2, MidpointRounding.AwayFromZero);
        }

        var debe = e.Lines.Sum(l => l.LocalDebit);
        var haber = e.Lines.Sum(l => l.LocalCredit);
        if (debe != haber)
        {
            var ajustarDebe = debe < haber;
            var linea = ajustarDebe ? e.Lines.Where(l => l.Debit != 0).MaxBy(l => l.Debit) : e.Lines.Where(l => l.Credit != 0).MaxBy(l => l.Credit);
            if (linea is not null)
            {
                if (ajustarDebe) linea.LocalDebit += haber - debe;
                else linea.LocalCredit += debe - haber;
            }
        }
        return null;
    }

    /// <summary>Balance de comprobación en moneda local: débitos, créditos y saldo por cuenta con movimiento.</summary>
    public async Task<List<AccountBalance>> TrialBalanceAsync(DateTime? from = null, DateTime? to = null)
    {
        var accounts = (await _accounts.GetAllAsync()).Where(a => a.IsPostable).ToDictionary(a => a.Code);
        var posted = await PostedAsync(from, to);
        var local = await LocalCurrencyAsync();

        var totals = new Dictionary<string, (decimal Debit, decimal Credit)>();
        foreach (var e in posted)
            foreach (var line in e.Lines)
            {
                if (Local(e, line, local) is not { } loc) continue;
                var t = totals.GetValueOrDefault(line.AccountCode);
                totals[line.AccountCode] = (t.Debit + loc.Debit, t.Credit + loc.Credit);
            }

        return totals
            .Where(kv => accounts.ContainsKey(kv.Key) && (kv.Value.Debit != 0 || kv.Value.Credit != 0))
            .Select(kv => new AccountBalance(accounts[kv.Key], kv.Value.Debit, kv.Value.Credit))
            .OrderBy(b => b.Account.Code)
            .ToList();
    }

    /// <summary>Libro mayor de una cuenta: sus movimientos con saldo acumulado.</summary>
    public async Task<List<LedgerRow>> LedgerAsync(string accountCode, DateTime? from = null, DateTime? to = null)
    {
        var account = (await _accounts.GetAllAsync()).FirstOrDefault(a => a.Code == accountCode);
        var debitNature = account is null || AccountTypes.IsDebit(account.Type);
        var posted = await PostedAsync(from, to);
        var local = await LocalCurrencyAsync();

        var movements = posted
            .OrderBy(e => AccountingDates.Day(e.Date)).ThenBy(e => e.Number)
            .SelectMany(e => e.Lines.Where(l => l.AccountCode == accountCode).Select(l => (Entry: e, Line: l)))
            .Where(m => Local(m.Entry, m.Line, local) is not null);

        var rows = new List<LedgerRow>();
        decimal running = 0;
        foreach (var m in movements)
        {
            var loc = Local(m.Entry, m.Line, local)!.Value;
            running += debitNature ? loc.Debit - loc.Credit : loc.Credit - loc.Debit;
            rows.Add(new LedgerRow(m.Entry, m.Line, running));
        }
        return rows;
    }

    // ---------- Posteo automático (facturas y pagos) ----------

    /// <summary>true si el documento ya tiene un asiento vigente (registrado y no revertido).</summary>
    public async Task<bool> IsPostedAsync(string source, string sourceId) =>
        (await _entries.FindAsync(e => e.Source == source && e.SourceId == sourceId)).Any(e => e.Status == "posted" && !e.IsReversed);

    /// <summary>Ids de origen ya contabilizados para un tipo de documento (p. ej. "invoice"). Un asiento revertido no cuenta.</summary>
    public async Task<HashSet<string>> PostedSourceIdsAsync(string source) =>
        (await _entries.FindAsync(e => e.Source == source)).Where(e => e.Status == "posted" && !e.IsReversed && e.SourceId is not null).Select(e => e.SourceId!).ToHashSet();

    /// <summary>Día contable de una factura: el del envío a Hacienda (el borrador pudo crearse en otro mes). Las antiguas solo tienen su fecha.</summary>
    private static DateTime InvoiceDay(ElectronicInvoice inv) => AccountingDates.Day(inv.IssuedAt ?? inv.Date);

    /// <summary>Genera el asiento de una factura aceptada: CxC ↔ Ventas + IVA por pagar (una nota de crédito invierte los signos).
    /// Idempotente: no duplica si ya existe el asiento de esa factura.</summary>
    public async Task<(bool Ok, string? Error)> PostInvoiceAsync(ElectronicInvoice inv, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        if (inv.Id is null) return (false, "La factura no está guardada.");
        if (inv.IsTest) return (false, "Es un documento de prueba: no se contabiliza.");
        if (await IsPostedAsync("invoice", inv.Id)) return (false, "La factura ya está contabilizada.");

        var settings = await _settings.GetAsync();
        var m = settings.Accounting;
        var missing = await MissingAccountsAsync(m.ReceivableAccount, m.SalesAccount, m.VatPayableAccount);
        if (missing is not null) return (false, missing);

        var isCredit = inv.Kind == "credit";
        var rec = new JournalLine { AccountCode = m.ReceivableAccount };
        var sales = new JournalLine { AccountCode = m.SalesAccount };
        var vat = new JournalLine { AccountCode = m.VatPayableAccount };

        if (!isCredit) { rec.Debit = inv.Total; sales.Credit = inv.Subtotal; vat.Credit = inv.Tax; }
        else { rec.Credit = inv.Total; sales.Debit = inv.Subtotal; vat.Debit = inv.Tax; }

        var lines = new List<JournalLine> { rec, sales };
        if (inv.Tax != 0) lines.Add(vat);

        // El tipo de cambio fijado al enviar a Hacienda manda mientras la moneda local sea el colón; si no, el vigente.
        var rate = (m.LocalCurrency == "CRC" ? inv.ExchangeRate : null) ?? settings.RateTo(m.LocalCurrency, inv.Currency);
        var desc = $"{(isCredit ? "Nota de crédito" : "Factura")} {inv.Clave ?? inv.Id} · {inv.ReceiverName}";
        var err = await PostEntryAsync("invoice", inv.Id, InvoiceDay(inv), desc, inv.Currency, lines, rate, actor);
        return err is null ? (true, null) : (false, err);
    }

    /// <summary>Genera el asiento de un pago recibido: Banco ↔ Cuentas por cobrar. Idempotente.</summary>
    public async Task<(bool Ok, string? Error)> PostPaymentAsync(PaymentLink link, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        if (link.Id is null) return (false, "El pago no está guardado.");
        if (link.IsTest) return (false, "Es un documento de prueba: no se contabiliza.");
        if (await IsPostedAsync("payment", link.Id)) return (false, "El pago ya está contabilizado.");

        var settings = await _settings.GetAsync();
        var m = settings.Accounting;
        var missing = await MissingAccountsAsync(m.BankAccount, m.ReceivableAccount);
        if (missing is not null) return (false, missing);

        var lines = new List<JournalLine>
        {
            new() { AccountCode = m.BankAccount, Debit = link.Amount },
            new() { AccountCode = m.ReceivableAccount, Credit = link.Amount },
        };
        var rate = settings.RateTo(m.LocalCurrency, link.Currency);
        var err = await PostEntryAsync("payment", link.Id, link.PaidAt ?? DateTime.UtcNow, $"Pago recibido · {link.Description}", link.Currency, lines, rate, actor);
        return err is null ? (true, null) : (false, err);
    }

    /// <summary>Intenta contabilizar sin lanzar excepciones (para los ganchos automáticos). Nunca rompe la operación origen.
    /// El motivo de un rechazo queda en el log.</summary>
    public async Task TryPostInvoiceAsync(ElectronicInvoice inv, string? by)
    {
        try
        {
            if (!(await _settings.GetAsync()).Accounting.AutoPost) return;
            var (ok, error) = await PostInvoiceAsync(inv, AccountingActor.System(by));
            if (!ok) _logger.LogWarning("No se contabilizó la factura {Id}: {Error}", inv.Id, error);
        }
        catch (Exception ex) { _logger.LogError(ex, "Error al contabilizar la factura {Id}", inv.Id); }
    }

    public async Task TryPostPaymentAsync(PaymentLink link, string? by)
    {
        try
        {
            if (!(await _settings.GetAsync()).Accounting.AutoPost) return;
            var (ok, error) = await PostPaymentAsync(link, AccountingActor.System(by));
            if (!ok) _logger.LogWarning("No se contabilizó el pago {Id}: {Error}", link.Id, error);
        }
        catch (Exception ex) { _logger.LogError(ex, "Error al contabilizar el pago {Id}", link.Id); }
    }

    /// <summary>Facturas y notas aceptadas, y pagos cobrados, que aún no tienen asiento vigente (los de prueba no cuentan). Más antiguos primero.</summary>
    public async Task<List<PendingPosting>> PendingPostingsAsync()
    {
        var postedInvoices = await PostedSourceIdsAsync("invoice");
        var postedPayments = await PostedSourceIdsAsync("payment");

        var invoices = (await _invoices.GetAllAsync())
            .Where(i => i.Id is not null && i.Status == "accepted" && !i.IsTest && !postedInvoices.Contains(i.Id))
            .Select(i => new PendingPosting("invoice", i.Id!, InvoiceDay(i),
                $"{(i.Kind == "credit" ? "Nota de crédito" : "Factura")} {i.Clave ?? i.Id} · {i.ReceiverName}", i.Total, i.Currency));

        var payments = (await _links.GetAllAsync())
            .Where(l => l.Id is not null && l.Status == PaymentStatuses.Paid && !l.IsTest && !postedPayments.Contains(l.Id))
            .Select(l => new PendingPosting("payment", l.Id!, AccountingDates.Day(l.PaidAt ?? l.CreatedAt), $"Pago recibido · {l.Description}", l.Amount, l.Currency));

        return invoices.Concat(payments).OrderBy(p => p.Date).ToList();
    }

    /// <summary>Contabiliza un pendiente de la lista (factura o nota aceptada, o pago cobrado).</summary>
    public async Task<(bool Ok, string? Error)> PostPendingAsync(string kind, string id, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        switch (kind)
        {
            case "invoice":
                var inv = await _invoices.GetByIdAsync(id);
                if (inv is null) return (false, "Factura no encontrada.");
                if (inv.Status != "accepted") return (false, "Solo se contabilizan facturas aceptadas por Hacienda.");
                return await PostInvoiceAsync(inv, actor);
            case "payment":
                var link = await _links.GetByIdAsync(id);
                if (link is null) return (false, "Pago no encontrado.");
                if (link.Status != PaymentStatuses.Paid) return (false, "Solo se contabilizan pagos cobrados.");
                return await PostPaymentAsync(link, actor);
            default:
                return (false, "Tipo de documento desconocido.");
        }
    }

    /// <summary>Cuentas de las líneas que no existen, están inactivas o son títulos de agrupación. Null si todas aceptan movimientos.</summary>
    private async Task<string?> UnusableAccountsAsync(IEnumerable<string> codes)
    {
        var byCode = (await _accounts.GetAllAsync()).ToDictionary(a => a.Code);
        var problems = new List<string>();
        foreach (var code in codes.Distinct())
        {
            if (!byCode.TryGetValue(code, out var acc)) problems.Add($"{code} (no existe)");
            else if (!acc.IsActive) problems.Add($"{code} (inactiva)");
            else if (!acc.IsPostable) problems.Add($"{code} (es un título, no acepta movimientos)");
        }
        return problems.Count == 0 ? null : "Cuentas que no aceptan movimientos: " + string.Join(", ", problems) + ".";
    }

    private async Task<string?> MissingAccountsAsync(params string[] codes)
    {
        var existing = (await _accounts.GetAllAsync()).Select(a => a.Code).ToHashSet();
        var missing = codes.Where(c => !existing.Contains(c)).ToList();
        return missing.Count == 0 ? null : $"Faltan cuentas en el plan: {string.Join(", ", missing)}. Revise la configuración contable.";
    }

    /// <summary>Crea el asiento de un documento. Devuelve null si quedó registrado, o el motivo si no cumple la partida doble ni las cuentas.</summary>
    private async Task<string?> PostEntryAsync(string source, string sourceId, DateTime date, string desc, string currency, List<JournalLine> lines, decimal? rate, AccountingActor actor)
    {
        var entry = new JournalEntry
        {
            Source = source, SourceId = sourceId, Date = AccountingDates.Day(date), Description = desc, Currency = currency,
            ExchangeRate = rate, Status = "posted", Lines = lines, CreatedBy = actor.Name, UpdatedBy = actor.Name,
        };
        var val = Validate(entry);
        if (val is not null) return val;
        var bad = await UnusableAccountsAsync(lines.Where(l => l.HasMovement).Select(l => l.AccountCode));
        if (bad is not null) return bad;
        var periodo = await PeriodErrorAsync(entry.Date, actor);
        if (periodo is not null) return periodo;

        await FillNamesAsync(entry);
        var sinTipo = ApplyLocal(entry, await LocalCurrencyAsync());
        if (sinTipo is not null) return sinTipo;
        var (ok, error) = await RegisterAsync(entry, actor);
        return ok ? null : error;
    }

    // ---------- Periodos contables ----------

    /// <summary>Estado del mes que contiene el día indicado. Un mes sin registro está abierto.</summary>
    public async Task<string> PeriodStatusAsync(DateTime day)
    {
        var d = AccountingDates.Day(day);
        var (year, month) = (d.Year, d.Month);
        var periodo = (await _periods.FindAsync(p => p.Year == year && p.Month == month)).FirstOrDefault();
        return periodo?.Status ?? PeriodStatuses.Open;
    }

    /// <summary>Motivo por el que no se puede escribir un asiento con esa fecha, o null. Bloqueado: nadie. Restringido: solo quien escribe a mano.</summary>
    public async Task<string?> PeriodErrorAsync(DateTime date, AccountingActor actor)
    {
        var d = AccountingDates.Day(date);
        var status = await PeriodStatusAsync(d);
        var mes = $"{d.Year}-{d.Month:00}";
        if (status == PeriodStatuses.Locked) return $"El periodo {mes} está bloqueado: no admite asientos.";
        if (status == PeriodStatuses.Restricted && actor.IsAutomatic) return $"El periodo {mes} está restringido: el posteo automático no escribe en él.";
        return null;
    }

    /// <summary>Los 12 meses del año con su estado y cuántos asientos registrados y borradores tiene cada uno.</summary>
    public async Task<List<AccountingPeriodInfo>> GetPeriodsAsync(int year)
    {
        var periodos = await _periods.FindAsync(p => p.Year == year);
        var asientos = (await _entries.GetAllAsync())
            .Select(e => (Mes: AccountingDates.Day(e.Date), e.Status))
            .Where(x => x.Mes.Year == year).ToList();
        return Enumerable.Range(1, 12).Select(m =>
        {
            var estado = periodos.FirstOrDefault(p => p.Month == m)?.Status ?? PeriodStatuses.Open;
            var del = asientos.Where(x => x.Mes.Month == m).ToList();
            return new AccountingPeriodInfo(year, m, estado, del.Count(x => x.Status == "posted"), del.Count(x => x.Status == "draft"));
        }).ToList();
    }

    /// <summary>Cambia el estado de un mes. Bloquear exige que no queden borradores ni asientos sin tipo de cambio en ese mes.</summary>
    public async Task<(bool Ok, string? Error)> SetPeriodStatusAsync(int year, int month, string status, AccountingActor actor)
    {
        if (!actor.CanWrite) return (false, AccountingAccess.Denied);
        if (month is < 1 or > 12) return (false, "El mes debe estar entre 1 y 12.");
        if (!PeriodStatuses.All.Any(s => s.Id == status)) return (false, "Estado de periodo desconocido.");
        var mes = $"{year}-{month:00}";

        if (status == PeriodStatuses.Locked)
        {
            var delMes = (await _entries.GetAllAsync()).Where(e => AccountingDates.Day(e.Date) is var d && d.Year == year && d.Month == month).ToList();
            var borradores = delMes.Count(e => e.Status == "draft");
            if (borradores > 0) return (false, $"No se puede bloquear el periodo {mes}: hay {borradores} borrador(es) fechados en ese mes. Muévalos o elimínelos antes.");
            var local = await LocalCurrencyAsync();
            var sinTipo = delMes.Count(e => e.Status == "posted" && e.ExchangeRate is null && !string.Equals(e.Currency, local, StringComparison.OrdinalIgnoreCase));
            if (sinTipo > 0) return (false, $"No se puede bloquear el periodo {mes}: hay {sinTipo} asiento(s) sin tipo de cambio.");
        }

        // Dos administradores pueden crear el mismo mes a la vez: el índice único lo impide y se vuelve a leer.
        for (var intento = 0; intento < 2; intento++)
        {
            var actual = (await _periods.FindAsync(p => p.Year == year && p.Month == month)).FirstOrDefault();
            try
            {
                if (actual is null)
                    await _periods.InsertAsync(new AccountingPeriod { Year = year, Month = month, Status = status, CreatedBy = actor.Name, UpdatedBy = actor.Name });
                else
                {
                    actual.Status = status;
                    actual.UpdatedBy = actor.Name;
                    await _periods.UpdateAsync(actual);
                }
                return (true, null);
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        }
        return (false, "No se pudo guardar el periodo: intente de nuevo.");
    }

    // ---------- Antigüedad de cuentas por cobrar (aging) ----------

    /// <summary>Antigüedad de saldos por cobrar, a partir de las cuotas no pagadas de los planes de pago.</summary>
    public async Task<List<AgingRow>> AgingAsync()
    {
        var plans = await _plans.GetAllAsync();
        var companies = (await _companies.GetAllAsync()).ToDictionary(c => c.Id!, c => c.Title);
        var contacts = (await _contacts.GetAllAsync()).ToDictionary(c => c.Id!, c => c.FullName);
        var today = DateTime.UtcNow.Date;

        var buckets = new Dictionary<string, (string Label, string? CompanyId, decimal[] B)>();
        foreach (var p in plans)
        {
            var key = p.CompanyId ?? p.ContactId ?? p.Id!;
            var label = (p.CompanyId is not null ? companies.GetValueOrDefault(p.CompanyId) : null)
                        ?? (p.ContactId is not null ? contacts.GetValueOrDefault(p.ContactId) : null)
                        ?? p.Title;
            if (!buckets.TryGetValue(key, out var row)) row = (label, p.CompanyId, new decimal[5]);

            foreach (var inst in p.Installments.Where(i => i.Status != InstallmentStatuses.Paid))
            {
                var daysOverdue = (today - inst.DueDate.Date).Days;
                var b = daysOverdue <= 0 ? 0 : daysOverdue <= 30 ? 1 : daysOverdue <= 60 ? 2 : daysOverdue <= 90 ? 3 : 4;
                row.B[b] += inst.Amount;
            }
            buckets[key] = row;
        }

        return buckets.Values
            .Select(r => new AgingRow(r.Label, r.CompanyId, r.B[0], r.B[1], r.B[2], r.B[3], r.B[4]))
            .Where(r => r.Total != 0)
            .OrderByDescending(r => r.Total)
            .ToList();
    }

    /// <summary>Saldo por cobrar vigente de una compañía (cuotas no pagadas de sus planes).</summary>
    public async Task<decimal> CompanyOutstandingAsync(string companyId)
    {
        var plans = await _plans.FindAsync(p => p.CompanyId == companyId);
        return plans.SelectMany(p => p.Installments).Where(i => i.Status != InstallmentStatuses.Paid).Sum(i => i.Amount);
    }

    // ---------- Catálogo base de Costa Rica ----------

    /// <summary>Plan de cuentas inicial. Los títulos de agrupación tienen IsPostable = false.</summary>
    private static readonly (string Code, string Name, AccountType Type, bool Postable)[] BaseChart =
    [
        // 1. Activo
        ("1", "ACTIVO", AccountType.Activo, false),
        ("1-01", "Activo circulante", AccountType.Activo, false),
        ("1-01-01", "Caja", AccountType.Activo, true),
        ("1-01-02", "Bancos", AccountType.Activo, true),
        ("1-01-03", "Cuentas por cobrar", AccountType.Activo, true),
        ("1-01-04", "Inventarios", AccountType.Activo, true),
        ("1-01-05", "IVA acreditable (crédito fiscal)", AccountType.Activo, true),
        ("1-02", "Activo fijo", AccountType.Activo, false),
        ("1-02-01", "Mobiliario y equipo", AccountType.Activo, true),
        ("1-02-02", "Equipo de cómputo", AccountType.Activo, true),
        ("1-02-03", "Vehículos", AccountType.Activo, true),
        ("1-02-04", "Depreciación acumulada", AccountType.Activo, true),

        // 2. Pasivo
        ("2", "PASIVO", AccountType.Pasivo, false),
        ("2-01", "Pasivo circulante", AccountType.Pasivo, false),
        ("2-01-01", "Cuentas por pagar", AccountType.Pasivo, true),
        ("2-01-02", "IVA por pagar (débito fiscal)", AccountType.Pasivo, true),
        ("2-01-03", "Impuesto sobre la renta por pagar", AccountType.Pasivo, true),
        ("2-01-04", "Sueldos por pagar", AccountType.Pasivo, true),
        ("2-01-05", "Cargas sociales por pagar (CCSS)", AccountType.Pasivo, true),
        ("2-02", "Pasivo a largo plazo", AccountType.Pasivo, false),
        ("2-02-01", "Préstamos por pagar", AccountType.Pasivo, true),

        // 3. Patrimonio
        ("3", "PATRIMONIO", AccountType.Patrimonio, false),
        ("3-01-01", "Capital social", AccountType.Patrimonio, true),
        ("3-01-02", "Utilidades acumuladas", AccountType.Patrimonio, true),
        ("3-01-03", "Utilidad o pérdida del periodo", AccountType.Patrimonio, true),

        // 4. Ingresos
        ("4", "INGRESOS", AccountType.Ingreso, false),
        ("4-01-01", "Ventas", AccountType.Ingreso, true),
        ("4-01-02", "Ingresos por servicios", AccountType.Ingreso, true),
        ("4-01-03", "Otros ingresos", AccountType.Ingreso, true),

        // 5. Gastos y costos
        ("5", "GASTOS Y COSTOS", AccountType.Gasto, false),
        ("5-01-01", "Costo de ventas", AccountType.Gasto, true),
        ("5-02", "Gastos de operación", AccountType.Gasto, false),
        ("5-02-01", "Sueldos y salarios", AccountType.Gasto, true),
        ("5-02-02", "Cargas sociales", AccountType.Gasto, true),
        ("5-02-03", "Alquileres", AccountType.Gasto, true),
        ("5-02-04", "Servicios públicos", AccountType.Gasto, true),
        ("5-02-05", "Gastos administrativos", AccountType.Gasto, true),
        ("5-02-06", "Gastos de ventas", AccountType.Gasto, true),
        ("5-02-07", "Depreciación", AccountType.Gasto, true),
        ("5-02-08", "Gastos financieros", AccountType.Gasto, true),
    ];
}
