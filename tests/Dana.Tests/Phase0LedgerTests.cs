using Dana.Data;
using Dana.Models;
using Dana.Services;
using Dana.Services.Accounting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dana.Tests;

/// <summary>Motor contable: fechas, moneda local, numeración concurrente, reversiones y periodos.
/// Cada prueba usa cuentas con código único y años propios (2101+) para los periodos: la base se comparte.</summary>
[Collection("mongo")]
public class Phase0LedgerTests
{
    private readonly MongoFixture _f;

    public Phase0LedgerTests(MongoFixture f)
    {
        _f = f;
        // El fixture de pruebas no crea los índices de asientos: esta clase depende de ellos.
        if (_f.Available) Svc.EnsureIndexesAsync().GetAwaiter().GetResult();
    }

    private bool Skip => !_f.Available;

    private AccountingService Svc => _f.Get<AccountingService>();
    private IRepository<Account> Cuentas => _f.Get<IRepository<Account>>();
    private IRepository<JournalEntry> Asientos => _f.Get<IRepository<JournalEntry>>();

    private static readonly AccountingActor Admin = new("Admin de prueba", true);
    private static readonly AccountingActor SinPermiso = new("Usuario de prueba", false);

    private static string Unico(string prefijo) => prefijo + "-" + Guid.NewGuid().ToString("N")[..8];

    private static DateTime Dia(int anio, int mes, int dia) => new(anio, mes, dia, 0, 0, 0, DateTimeKind.Utc);

    private async Task<Account> CuentaAsync()
    {
        var acc = new Account { Code = Unico("L"), Name = "Cuenta de prueba", Type = AccountType.Activo, IsPostable = true, IsActive = true };
        await Cuentas.InsertAsync(acc);
        return acc;
    }

    /// <summary>Asiento en borrador: <paramref name="monto"/> al debe de una cuenta y al haber de otra.</summary>
    private static JournalEntry AsientoEquilibrado(string debe, string haber, decimal monto = 10m) => new()
    {
        Description = "Asiento de prueba",
        Lines = new List<JournalLine>
        {
            new() { AccountCode = debe, Debit = monto },
            new() { AccountCode = haber, Credit = monto },
        },
    };

    private async Task<ElectronicInvoice> FacturaAsync(string moneda = "CRC", DateTime? fecha = null, string status = "accepted")
    {
        var inv = new ElectronicInvoice
        {
            Provider = "senda", Status = status, Kind = "invoice", Currency = moneda, ReceiverName = "Cliente de prueba",
            Date = fecha ?? AccountingDates.Today(),
            Lines = new List<InvoiceLine> { new() { Description = "Servicio", UnitPrice = 100m, TaxRate = 13m } },
        };
        await _f.Get<IRepository<ElectronicInvoice>>().InsertAsync(inv);
        return inv;
    }

    /// <summary>Apunta el posteo automático a las cuentas indicadas. Devuelve la función que restaura los ajustes previos.</summary>
    private async Task<Func<Task>> MapaAsync(string banco, string cobrar, string ventas, string iva)
    {
        var settings = _f.Get<SettingsService>();
        var s = await settings.GetAsync();
        var m = s.Accounting;
        var previo = (m.AutoPost, m.BankAccount, m.ReceivableAccount, m.SalesAccount, m.VatPayableAccount);
        m.AutoPost = false;
        m.BankAccount = banco; m.ReceivableAccount = cobrar; m.SalesAccount = ventas; m.VatPayableAccount = iva;
        await settings.SaveAsync(s);

        return async () =>
        {
            (m.AutoPost, m.BankAccount, m.ReceivableAccount, m.SalesAccount, m.VatPayableAccount) = previo;
            await settings.SaveAsync(s);
        };
    }

    /// <summary>Crea, guarda y registra un asiento equilibrado; devuelve su id.</summary>
    private async Task<string> RegistradoAsync(string debe, string haber, decimal monto = 10m, DateTime? fecha = null)
    {
        var e = AsientoEquilibrado(debe, haber, monto);
        if (fecha is not null) e.Date = fecha.Value;
        Assert.True((await Svc.SaveDraftAsync(e, Admin)).Ok);
        Assert.True((await Svc.PostAsync(e.Id!, Admin)).Ok);
        return e.Id!;
    }

    /// <summary>Otra instancia del servicio sobre la misma base: su semáforo es distinto, así que solo el índice la detiene.</summary>
    private AccountingService OtraInstancia() => new(
        _f.Get<IRepository<Account>>(), _f.Get<IRepository<JournalEntry>>(), _f.Get<IRepository<PaymentPlan>>(),
        _f.Get<IRepository<Company>>(), _f.Get<IRepository<Contact>>(), _f.Get<IRepository<ElectronicInvoice>>(),
        _f.Get<IRepository<PaymentLink>>(), _f.Get<IRepository<AccountingPeriod>>(), _f.Get<SettingsService>(),
        NullLogger<AccountingService>.Instance);

    // ---------- D1. Fechas contables ----------

    [Fact]
    public void FechaContableSeNormalizaAlDiaDeCostaRica()
    {
        var sinZona = AccountingDates.Day(new DateTime(2026, 12, 15));
        Assert.Equal(Dia(2026, 12, 15), sinZona);
        Assert.Equal(DateTimeKind.Utc, sinZona.Kind);

        Assert.Equal(Dia(2026, 12, 15), AccountingDates.Day(Dia(2026, 12, 15)));
        Assert.Equal(Dia(2026, 12, 15), AccountingDates.Day(new DateTime(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(Dia(2026, 12, 14), AccountingDates.Day(new DateTime(2026, 12, 15, 3, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void HoyEnCostaRicaCambiaALasSeisDeLaManana()
    {
        // A las 02:00 UTC del 15 todavía es el 14 en Costa Rica.
        var hoy = AccountingDates.Today(new DateTime(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc));
        Assert.Equal(Dia(2026, 12, 14), hoy);
        Assert.Equal(DateTimeKind.Utc, hoy.Kind);
    }

    // ---------- D3. Numeración concurrente ----------

    [Fact]
    public async Task CienRegistrosSimultaneosRecibenNumerosDistintosYConsecutivos()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var ids = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            var e = AsientoEquilibrado(a.Code, b.Code);
            Assert.True((await Svc.SaveDraftAsync(e, Admin)).Ok);
            ids.Add(e.Id!);
        }

        // Task.Run: cada registro corre en su propio hilo; sin ello las llamadas se ejecutan en secuencia.
        var resultados = await Task.WhenAll(ids.Select(id => Task.Run(() => Svc.PostAsync(id, Admin))));
        Assert.True(resultados.All(r => r.Ok), string.Join(" | ", resultados.Where(r => !r.Ok).Select(r => r.Error)));

        var numeros = new List<int>();
        foreach (var id in ids) numeros.Add((await Svc.GetEntryAsync(id))!.Number);
        Assert.Equal(100, numeros.Distinct().Count());
        Assert.Equal(100, numeros.Max() - numeros.Min() + 1);
    }

    [Fact]
    public async Task MismoBorradorRegistradoVeinteVecesTieneUnSoloExitoYUnNumero()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var e = AsientoEquilibrado(a.Code, b.Code);
        Assert.True((await Svc.SaveDraftAsync(e, Admin)).Ok);

        var resultados = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Svc.PostAsync(e.Id!, Admin))));
        Assert.Equal(1, resultados.Count(r => r.Ok));
        Assert.True(resultados.Where(r => !r.Ok).All(r => r.Error is not null), "los perdedores deben explicar por qué");

        var registrado = (await Svc.GetEntryAsync(e.Id))!;
        Assert.Equal("posted", registrado.Status);
        Assert.Equal(1, (await Asientos.FindAsync(x => x.Number == registrado.Number)).Count);
    }

    [Fact]
    public async Task MismaFacturaContabilizadaVeinteVecesDaUnSoloAsiento()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var factura = await FacturaAsync();
            var resultados = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Svc.PostPendingAsync("invoice", factura.Id!, Admin))));
            Assert.Equal(1, resultados.Count(r => r.Ok));
            Assert.Equal(1, (await Asientos.FindAsync(x => x.SourceId == factura.Id)).Count(x => x.Status == "posted"));
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task DosInstanciasSobreLaMismaBaseNoRepiten()
    {
        if (Skip) return;
        var otra = OtraInstancia();
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var ids = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var e = AsientoEquilibrado(a.Code, b.Code);
            Assert.True((await Svc.SaveDraftAsync(e, Admin)).Ok);
            ids.Add(e.Id!);
        }

        // Pares y nones por instancias distintas: sus semáforos no se ven, así que los choques llegan al índice.
        var resultados = await Task.WhenAll(ids.Select((id, i) => Task.Run(() => (i % 2 == 0 ? Svc : otra).PostAsync(id, Admin))));
        Assert.True(resultados.All(r => r.Ok), string.Join(" | ", resultados.Where(r => !r.Ok).Select(r => r.Error)));

        var numeros = new List<int>();
        foreach (var id in ids) numeros.Add((await Svc.GetEntryAsync(id))!.Number);
        Assert.Equal(40, numeros.Distinct().Count());
        Assert.Equal(40, numeros.Max() - numeros.Min() + 1);
    }

    // ---------- D2. Moneda local ----------

    [Fact]
    public async Task RedondeoEnMonedaLocalCuadraExactamente()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        // 1.02 USD a 505.37 = 515.4774 → 515.48; tres abonos de 0.34 = 171.83 c/u → 515.49. Debe cuadrar en 515.49.
        var e = new JournalEntry
        {
            Description = "Redondeo", Currency = "USD", ExchangeRate = 505.37m,
            Lines = new List<JournalLine>
            {
                new() { AccountCode = a.Code, Debit = 1.02m },
                new() { AccountCode = b.Code, Credit = 0.34m },
                new() { AccountCode = b.Code, Credit = 0.34m },
                new() { AccountCode = b.Code, Credit = 0.34m },
            },
        };
        Assert.True((await Svc.SaveDraftAsync(e, Admin)).Ok);
        Assert.True((await Svc.PostAsync(e.Id!, Admin)).Ok);

        var registrado = (await Svc.GetEntryAsync(e.Id))!;
        var debe = registrado.Lines.Sum(l => l.LocalDebit);
        var haber = registrado.Lines.Sum(l => l.LocalCredit);
        Assert.Equal(debe, haber, 2);
        Assert.Equal(515.49m, debe, 2);
        Assert.Equal(505.37m, registrado.ExchangeRate!.Value, 2);
    }

    [Fact]
    public async Task SinTipoDeCambioNoSeContabilizaYSigueEnPendientes()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            // JPY no está en las tasas de AppSettings: no hay tipo de cambio para convertirla.
            var factura = await FacturaAsync("JPY");
            var (ok, error) = await Svc.PostPendingAsync("invoice", factura.Id!, Admin);
            Assert.False(ok);
            Assert.Contains("Falta el tipo de cambio de JPY", error);
            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task AsientoAntiguoEnMonedaExtranjeraSaleDeSaldosHastaCompletarElTipo()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        // Asiento anterior a la moneda local: registrado en JPY, sin importes locales ni tipo de cambio.
        var viejo = new JournalEntry
        {
            Description = "Asiento antiguo", Currency = "JPY", Status = "posted", Source = "manual",
            Lines = new List<JournalLine> { new() { AccountCode = a.Code, Debit = 10m }, new() { AccountCode = b.Code, Credit = 10m } },
        };
        await Asientos.InsertAsync(viejo);

        Assert.DoesNotContain(await Svc.TrialBalanceAsync(), x => x.Account.Code == a.Code);
        Assert.Contains(await Svc.EntriesMissingRateAsync(), e => e.Id == viejo.Id);

        Assert.True((await Svc.SetExchangeRateAsync(viejo.Id!, 2m, Admin)).Ok);
        Assert.Contains(await Svc.TrialBalanceAsync(), x => x.Account.Code == a.Code && x.Debit == 20m);
        Assert.DoesNotContain(await Svc.EntriesMissingRateAsync(), e => e.Id == viejo.Id);
        Assert.Equal("El asiento ya tiene tipo de cambio.", (await Svc.SetExchangeRateAsync(viejo.Id!, 3m, Admin)).Error);
    }

    [Fact]
    public async Task USDyCRCEnLaMismaCuentaSumanEnMonedaLocal()
    {
        if (Skip) return;
        var (x, y) = (await CuentaAsync(), await CuentaAsync());
        var usd = new JournalEntry
        {
            Description = "Cobro en USD", Currency = "USD", ExchangeRate = 500m,
            Lines = new List<JournalLine> { new() { AccountCode = x.Code, Debit = 10m }, new() { AccountCode = y.Code, Credit = 10m } },
        };
        Assert.True((await Svc.SaveDraftAsync(usd, Admin)).Ok);
        Assert.True((await Svc.PostAsync(usd.Id!, Admin)).Ok);
        var crc = AsientoEquilibrado(x.Code, y.Code, 1000m);
        Assert.True((await Svc.SaveDraftAsync(crc, Admin)).Ok);
        Assert.True((await Svc.PostAsync(crc.Id!, Admin)).Ok);

        // 10 USD × 500 + 1000 CRC = 6000 en la moneda local.
        Assert.Contains(await Svc.TrialBalanceAsync(), b => b.Account.Code == x.Code && b.Debit == 6000m);
        Assert.Contains(await Svc.TrialBalanceAsync(), b => b.Account.Code == y.Code && b.Credit == 6000m);
        var mayor = await Svc.LedgerAsync(x.Code);
        Assert.Equal(6000m, mayor[^1].Running, 2);
    }

    // ---------- D4. Reversión ----------

    [Fact]
    public async Task ReversionDejaSaldoCeroYElDocumentoVuelveAPendientes()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var factura = await FacturaAsync();
            Assert.True((await Svc.PostPendingAsync("invoice", factura.Id!, Admin)).Ok);
            var original = (await Svc.GetEntriesAsync()).First(e => e.SourceId == factura.Id);

            var (ok, error, reversion) = await Svc.ReverseAsync(original.Id!, null, Admin);
            Assert.True(ok, error);
            Assert.NotNull(reversion);
            Assert.Equal(113m, reversion!.TotalDebit, 2);
            Assert.Equal(113m, reversion.TotalCredit, 2);
            Assert.Equal(original.Id, reversion.ReversalOfId);
            var marcado = (await Svc.GetEntryAsync(original.Id))!;
            Assert.True(marcado.IsReversed);
            Assert.Equal(reversion.Id, marcado.ReversedById);

            var saldos = await Svc.TrialBalanceAsync();
            Assert.DoesNotContain(saldos, b => (b.Account.Code == cobrar.Code || b.Account.Code == ventas.Code || b.Account.Code == iva.Code) && b.Balance != 0);

            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);
            Assert.True((await Svc.PostPendingAsync("invoice", factura.Id!, Admin)).Ok, "el documento revertido se puede contabilizar otra vez");
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task NoSeRevierteDosVecesNiSeRevierteUnaReversion()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var id = await RegistradoAsync(a.Code, b.Code, fecha: Dia(2026, 12, 1));

        var anterior = await Svc.ReverseAsync(id, Dia(2026, 11, 30), Admin);
        Assert.False(anterior.Ok);
        Assert.Contains("anterior", anterior.Error);

        var primera = await Svc.ReverseAsync(id, null, Admin);
        Assert.True(primera.Ok, primera.Error);
        Assert.Equal("El asiento ya fue revertido.", (await Svc.ReverseAsync(id, null, Admin)).Error);
        Assert.Equal("Una reversión no se puede revertir.", (await Svc.ReverseAsync(primera.Reversal!.Id!, null, Admin)).Error);
    }

    [Fact]
    public async Task ReanudaTrasUnCorteSinDuplicarLaReversion()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var id = await RegistradoAsync(a.Code, b.Code);
        var original = (await Svc.GetEntryAsync(id))!;

        // Simula un corte: la reversión quedó guardada pero el original no se marcó.
        var previa = new JournalEntry
        {
            Source = "reversal", SourceId = original.Id, ReversalOfId = original.Id, Status = "posted", Description = "Reversión previa",
            Currency = original.Currency, ExchangeRate = original.ExchangeRate, Date = original.Date,
            Lines = original.Lines.Select(l => new JournalLine { AccountCode = l.AccountCode, AccountName = l.AccountName, Debit = l.Credit, Credit = l.Debit, LocalDebit = l.LocalCredit, LocalCredit = l.LocalDebit }).ToList(),
        };
        await Asientos.InsertAsync(previa);

        var (ok, error, reversion) = await Svc.ReverseAsync(id, null, Admin);
        Assert.True(ok, error);
        Assert.Equal(previa.Id, reversion!.Id);
        Assert.True((await Svc.GetEntryAsync(id))!.IsReversed);
        Assert.Equal(1, (await Asientos.FindAsync(x => x.Source == "reversal" && x.SourceId == id)).Count);
    }

    // ---------- D5. Periodos ----------

    [Fact]
    public async Task PeriodoBloqueadoRechazaRegistrarRevertirYContabilizar()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var (a, b) = (await CuentaAsync(), await CuentaAsync());
            var registrado = await RegistradoAsync(a.Code, b.Code, fecha: Dia(2101, 5, 10));
            var factura = await FacturaAsync(fecha: Dia(2101, 5, 12));

            Assert.True((await Svc.SetPeriodStatusAsync(2101, 5, PeriodStatuses.Locked, Admin)).Ok);

            // Los borradores se pueden guardar en un periodo bloqueado, pero no registrar.
            var borrador = AsientoEquilibrado(a.Code, b.Code);
            borrador.Date = Dia(2101, 5, 20);
            Assert.True((await Svc.SaveDraftAsync(borrador, Admin)).Ok);
            var alRegistrar = await Svc.PostAsync(borrador.Id!, Admin);
            Assert.False(alRegistrar.Ok);
            Assert.Contains("bloqueado", alRegistrar.Error);

            var alRevertir = await Svc.ReverseAsync(registrado, Dia(2101, 5, 20), Admin);
            Assert.False(alRevertir.Ok);
            Assert.Contains("bloqueado", alRevertir.Error);

            var alContabilizar = await Svc.PostPendingAsync("invoice", factura.Id!, Admin);
            Assert.False(alContabilizar.Ok);
            Assert.Contains("bloqueado", alContabilizar.Error);
            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);

            // La regla mira la fecha de la reversión: una fecha en un mes abierto sí se acepta.
            Assert.True((await Svc.ReverseAsync(registrado, Dia(2101, 6, 2), Admin)).Ok);

            Assert.True((await Svc.SetPeriodStatusAsync(2101, 5, PeriodStatuses.Open, Admin)).Ok);
            Assert.True((await Svc.PostAsync(borrador.Id!, Admin)).Ok, "reabierto el periodo, el borrador se registra");
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task PeriodoRestringidoRechazaSoloLoAutomatico()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var factura = await FacturaAsync(fecha: Dia(2102, 7, 5));
            Assert.True((await Svc.SetPeriodStatusAsync(2102, 7, PeriodStatuses.Restricted, Admin)).Ok);

            var automatico = await Svc.PostInvoiceAsync(factura, AccountingActor.System());
            Assert.False(automatico.Ok);
            Assert.Contains("restringido", automatico.Error);
            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);

            var manual = await Svc.PostPendingAsync("invoice", factura.Id!, Admin);
            Assert.True(manual.Ok, manual.Error);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task NoSeBloqueaConBorradoresYReabrirFunciona()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var borrador = AsientoEquilibrado(a.Code, b.Code);
        borrador.Date = Dia(2103, 8, 3);
        Assert.True((await Svc.SaveDraftAsync(borrador, Admin)).Ok);

        var conBorrador = await Svc.SetPeriodStatusAsync(2103, 8, PeriodStatuses.Locked, Admin);
        Assert.False(conBorrador.Ok);
        Assert.Contains("1 borrador", conBorrador.Error);
        Assert.Equal(1, (await Svc.GetPeriodsAsync(2103)).First(p => p.Month == 8).Drafts);
        Assert.Equal(AccountingAccess.Denied, (await Svc.SetPeriodStatusAsync(2103, 8, PeriodStatuses.Locked, SinPermiso)).Error);

        Assert.True((await Svc.DeleteDraftAsync(borrador.Id!, Admin)).Ok);
        Assert.True((await Svc.SetPeriodStatusAsync(2103, 8, PeriodStatuses.Locked, Admin)).Ok);
        var periodos = await Svc.GetPeriodsAsync(2103);
        Assert.Equal(12, periodos.Count);
        Assert.Equal(PeriodStatuses.Locked, periodos.First(p => p.Month == 8).Status);
        Assert.Equal(PeriodStatuses.Open, periodos.First(p => p.Month == 9).Status);

        Assert.True((await Svc.SetPeriodStatusAsync(2103, 8, PeriodStatuses.Open, Admin)).Ok);
        Assert.Equal(PeriodStatuses.Open, await Svc.PeriodStatusAsync(Dia(2103, 8, 3)));
    }

    [Fact]
    public async Task NoSeBloqueaConAsientosSinTipoDeCambio()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var viejo = new JournalEntry
        {
            Description = "Sin tipo", Currency = "JPY", Status = "posted", Source = "manual", Date = Dia(2104, 1, 10),
            Lines = new List<JournalLine> { new() { AccountCode = a.Code, Debit = 10m }, new() { AccountCode = b.Code, Credit = 10m } },
        };
        await Asientos.InsertAsync(viejo);

        var (ok, error) = await Svc.SetPeriodStatusAsync(2104, 1, PeriodStatuses.Locked, Admin);
        Assert.False(ok);
        Assert.Contains("sin tipo de cambio", error);
    }

    [Fact]
    public async Task UnBorradorAbiertoNoPisaElAsientoYaRegistrado()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var e = AsientoEquilibrado(a.Code, b.Code);
        await Svc.SaveDraftAsync(e, Admin);
        var copia = (await Svc.GetEntryAsync(e.Id))!;
        Assert.True((await Svc.PostAsync(e.Id!, Admin)).Ok);

        copia.Lines[0].Debit = copia.Lines[1].Credit = 999m;
        Assert.False((await Svc.SaveDraftAsync(copia, Admin)).Ok);
        // La misma carrera, pasada la primera comprobación: la escritura condicionada también la rechaza.
        Assert.False(await Asientos.UpdateIfAsync(copia, x => x.Status == "draft"));
        var guardado = (await Svc.GetEntryAsync(e.Id))!;
        Assert.Equal("posted", guardado.Status);
        Assert.Equal(10m, guardado.TotalDebit);
    }

    [Fact]
    public async Task LaFacturaSeContabilizaConLaFechaDeEnvioEnCostaRica()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var factura = await FacturaAsync(fecha: Dia(2103, 1, 20));
            factura.IssuedAt = new DateTime(2103, 3, 1, 4, 0, 0, DateTimeKind.Utc); // 28 de febrero, 10 p. m. en Costa Rica
            await _f.Get<IRepository<ElectronicInvoice>>().UpdateAsync(factura);
            Assert.True((await Svc.PostPendingAsync("invoice", factura.Id!, Admin)).Ok);
            Assert.Equal(Dia(2103, 2, 28), (await Svc.GetEntriesAsync()).First(x => x.SourceId == factura.Id).Date);
        }
        finally { await restaurar(); }
    }
}
