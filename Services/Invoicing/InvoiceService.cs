using System.Text.RegularExpressions;
using Dana.Data;
using Dana.Models;
using Dana.Services.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace Dana.Services.Invoicing;

public class InvoiceService
{
    private static readonly Regex Cabys = new(@"^\d{13}$", RegexOptions.Compiled);
    private static readonly Regex Clave = new(@"^\d{50}$", RegexOptions.Compiled);

    /// <summary>Códigos de referencia de Hacienda (anexos 4.4) que puede usar una nota de crédito.</summary>
    public static readonly (string Id, string Label)[] ReferenceCodes =
    [
        ("01", "Anula la factura (mismo mes)"),
        ("02", "Corrige el monto (mismo mes)"),
        ("06", "Devolución de mercancía"),
        ("13", "Anula por error (factura de un mes anterior)"),
        ("14", "Corrige el monto por error (mes anterior)"),
    ];

    /// <summary>Código sugerido: 01/02 si la factura es del mismo mes, 13/14 si es de un mes anterior. Se compara el mes en hora de Costa Rica (UTC-6 fijo).</summary>
    public static string SuggestReferenceCode(ElectronicInvoice note, DateTime nowUtc)
    {
        var cr = TimeSpan.FromHours(-6);
        var refCr = ToUtc(note.ReferenceDate ?? note.Date) + cr;
        var nowCr = ToUtc(nowUtc) + cr;
        var sameMonth = refCr.Year == nowCr.Year && refCr.Month == nowCr.Month;
        // Con notas parciales previas el total de esta nota nunca iguala al de la factura, así que aquí "anula" solo aplica sin ellas.
        var anula = note.ReferenceTotal == note.Total;
        return sameMonth ? (anula ? "01" : "02") : (anula ? "13" : "14");
    }

    /// <summary>Hacienda usa la hora local: una fecha sin zona se toma como UTC y una local se convierte.</summary>
    private static DateTime ToUtc(DateTime d) =>
        d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);

    private readonly IRepository<ElectronicInvoice> _invoices;
    private readonly IElectronicInvoiceProvider _real;
    private readonly SandboxInvoiceProvider _sandbox;
    private readonly IntegrationService _integrations;
    private readonly IServiceProvider _sp;
    private readonly ILogger<InvoiceService> _logger;

    public InvoiceService(IRepository<ElectronicInvoice> invoices, IElectronicInvoiceProvider real, SandboxInvoiceProvider sandbox, IntegrationService integrations, IServiceProvider sp, ILogger<InvoiceService> logger)
    {
        _invoices = invoices;
        _real = real;
        _sandbox = sandbox;
        _integrations = integrations;
        _sp = sp;
        _logger = logger;
    }

    /// <summary>Proveedor activo: el de pruebas si el modo Sandbox está encendido, si no el real.</summary>
    private IElectronicInvoiceProvider _provider => _integrations.Sandbox ? _sandbox : _real;

    public bool Sandbox => _integrations.Sandbox;
    public bool IsProviderConfigured => _provider.IsConfigured;
    public string ProviderName => _provider.Name;

    public Task<List<ElectronicInvoice>> GetAllAsync() => _invoices.GetAllAsync();
    public Task<ElectronicInvoice?> GetAsync(string? id) => _invoices.GetByIdAsync(id);

    /// <summary>Guarda un borrador. Las facturas ya enviadas no se pueden editar.</summary>
    public async Task<(bool Ok, string? Error)> SaveDraftAsync(ElectronicInvoice invoice)
    {
        if (invoice.Id is not null)
        {
            var current = await _invoices.GetByIdAsync(invoice.Id);
            if (current is not null && current.Status is not ("draft" or "rejected"))
                return (false, "Solo se pueden editar facturas en borrador o rechazadas.");
        }

        invoice.Provider = _provider.Name;
        if (invoice.Id is null) await _invoices.InsertAsync(invoice);
        else await _invoices.UpdateAsync(invoice);
        return (true, null);
    }

    /// <summary>Envía la factura al proveedor. Si falla, queda en borrador con el error registrado.</summary>
    public async Task<(bool Ok, string? Error)> SubmitAsync(string id)
    {
        var invoice = await _invoices.GetByIdAsync(id);
        if (invoice is null) return (false, "Factura no encontrada.");
        if (invoice.Status is not ("draft" or "rejected")) return (false, "Solo se pueden enviar facturas en borrador o rechazadas.");

        // Las notas creadas antes de guardar la referencia no la tienen: se completa desde la factura original.
        if (invoice.Kind == "credit" && invoice.ReferenceId is not null)
        {
            var original = await _invoices.GetByIdAsync(invoice.ReferenceId);
            if (original is not null && string.IsNullOrEmpty(invoice.ReferenceClave) && original.Clave is not null)
            {
                invoice.ReferenceClave = original.Clave;
                invoice.ReferenceDate ??= original.IssuedAt ?? original.Date;
                invoice.ReferenceTotal ??= original.Total;
            }
        }

        var validation = Validate(invoice);
        if (validation is not null) return Fail(invoice, validation);

        // Notas parciales: la suma de las otras notas vigentes más esta no puede pasar del total de la factura.
        if (invoice.Kind == "credit" && invoice.ReferenceId is not null)
        {
            var original = await _invoices.GetByIdAsync(invoice.ReferenceId);
            if (original is not null)
            {
                var otras = await _invoices.FindAsync(n => n.Kind == "credit" && n.ReferenceId == original.Id && n.Id != invoice.Id && (n.Status == "submitted" || n.Status == "accepted"));
                var saldo = original.Total - otras.Sum(n => n.Total);
                if (invoice.Total > saldo)
                    return Fail(invoice, $"El saldo disponible de la factura es {saldo:N2} {original.Currency}; esta nota suma {invoice.Total:N2}.");
            }
        }

        // Tipo de cambio a colones fijado antes de enviar: Hacienda lo recibe y el asiento contable lo usa.
        // Una nota hereda el de su factura original. Una factura rechazada que se reenvía toma el vigente, no el del primer intento.
        if (invoice.Kind != "credit" || invoice.ExchangeRate is null)
        {
            decimal? rate = null;
            if (invoice.Kind == "credit" && invoice.ReferenceId is not null)
                rate = (await _invoices.GetByIdAsync(invoice.ReferenceId))?.ExchangeRate;
            rate ??= (await _sp.GetRequiredService<SettingsService>().GetAsync()).RateTo("CRC", invoice.Currency);
            if (rate is null) return Fail(invoice, $"Falta el tipo de cambio de {invoice.Currency}: configúrelo antes de enviar.");
            invoice.ExchangeRate = rate;
        }
        if (!_provider.IsConfigured) return Fail(invoice, "No hay proveedor de facturación electrónica configurado.");

        var result = await _provider.SubmitAsync(invoice);
        if (!result.Ok) return Fail(invoice, result.Error ?? "El proveedor rechazó la solicitud.");

        invoice.Status = "submitted";
        invoice.Clave = result.Clave;
        invoice.ExternalId = result.ExternalId;
        invoice.IssuedAt = DateTime.UtcNow;
        invoice.LastError = null;
        invoice.Provider = _provider.Name;
        await _invoices.UpdateAsync(invoice);
        return (true, null);
    }

    /// <summary>Consulta al proveedor el estado de una factura enviada (aceptada o rechazada por Hacienda).</summary>
    public async Task<(bool Ok, string? Error)> RefreshStatusAsync(string id)
    {
        var invoice = await _invoices.GetByIdAsync(id);
        if (invoice is null) return (false, "Factura no encontrada.");
        if (invoice.Status != "submitted") return (false, "Solo se consulta el estado de facturas enviadas.");

        var result = await _provider.GetStatusAsync(invoice);
        if (result.Status is null) return (false, result.Error ?? "No se pudo consultar el estado.");

        invoice.Status = result.Status;
        invoice.LastError = result.Status == "rejected" ? result.Error : null;
        await _invoices.UpdateAsync(invoice);
        if (invoice.Status == "accepted")
            try { await _sp.GetRequiredService<Dana.Services.Accounting.AccountingService>().TryPostInvoiceAsync(invoice, invoice.UpdatedBy); } catch { }
        return (true, null);
    }

    /// <summary>Anula una factura (no genera otra factura; marca el estado como anulada).</summary>
    public async Task<(bool Ok, string? Error)> CancelAsync(string id)
    {
        var invoice = await _invoices.GetByIdAsync(id);
        if (invoice is null) return (false, "Factura no encontrada.");
        if (invoice.Status == "cancelled") return (false, "La factura ya está anulada.");
        // Lo aceptado por Hacienda se corrige con una nota de crédito, no borrando el comprobante.
        if (invoice.Status == "accepted")
            return (false, invoice.Kind == "credit" ? "Una nota de crédito aceptada no se puede anular." : "Una factura aceptada por Hacienda no se anula: emita una nota de crédito.");
        if (invoice.Status == "submitted") return (false, "Espere la respuesta de Hacienda antes de continuar.");
        if (invoice.Status is not ("draft" or "rejected")) return (false, "Solo se anulan facturas en borrador o rechazadas.");
        invoice.Status = "cancelled";
        await _invoices.UpdateAsync(invoice);
        return (true, null);
    }

    /// <summary>Crea (en borrador) una nota de crédito que revierte una factura aceptada.</summary>
    public async Task<(ElectronicInvoice? Note, string? Error)> CreateCreditNoteAsync(string id)
    {
        var inv = await _invoices.GetByIdAsync(id);
        if (inv is null) return (null, "Factura no encontrada.");
        if (inv.Kind == "credit") return (null, "No se puede acreditar una nota de crédito.");
        if (inv.Status != "accepted") return (null, "Solo se emiten notas de crédito de facturas aceptadas.");
        if (string.IsNullOrEmpty(inv.Clave)) return (null, "La factura no tiene clave de Hacienda, no se puede acreditar.");
        // Varias notas parciales son válidas, pero no mientras una esté pendiente ni después de acreditar el total.
        var notes = await _invoices.FindAsync(n => n.Kind == "credit" && n.ReferenceId == inv.Id);
        if (notes.Any(n => n.Status is "draft" or "submitted")) return (null, "Ya hay una nota de crédito pendiente de envío o de respuesta de Hacienda.");
        if (notes.Where(n => n.Status == "accepted").Sum(n => n.Total) >= inv.Total) return (null, "La factura ya está acreditada en su totalidad.");
        var note = new ElectronicInvoice
        {
            Kind = "credit", ReferenceId = inv.Id, Provider = _provider.Name,
            ReceiverName = inv.ReceiverName, ReceiverId = inv.ReceiverId, ReceiverEmail = inv.ReceiverEmail,
            Currency = inv.Currency, DealId = inv.DealId, QuoteId = inv.QuoteId, ContactId = inv.ContactId, CompanyId = inv.CompanyId,
            SaleCondition = inv.SaleCondition, CreditDays = inv.CreditDays,
            ReferenceClave = inv.Clave, ReferenceDate = inv.IssuedAt ?? inv.Date, ReferenceTotal = inv.Total,
            Notes = $"Nota de crédito de la factura {inv.Clave ?? inv.Id}",
            Lines = inv.Lines.Select(l => new InvoiceLine { Cabys = l.Cabys, Description = "NC: " + l.Description, Quantity = l.Quantity, Unit = l.Unit, UnitPrice = l.UnitPrice, DiscountPercent = l.DiscountPercent, TaxRate = l.TaxRate }).ToList(),
        };
        await _invoices.InsertAsync(note);
        return (note, null);
    }

    private (bool Ok, string? Error) Fail(ElectronicInvoice invoice, string error)
    {
        _logger.LogWarning("Factura {Id} no enviada: {Error}", invoice.Id, error);
        invoice.LastError = error;
        return (false, error);
    }

    /// <summary>Requisitos mínimos antes de enviar a Hacienda. Devuelve null si la factura es válida.</summary>
    public static string? Validate(ElectronicInvoice invoice)
    {
        if (invoice.Lines.Count == 0) return "La factura no tiene líneas.";
        if (string.IsNullOrWhiteSpace(invoice.ReceiverName)) return "Falta el nombre del receptor.";
        if (string.IsNullOrWhiteSpace(invoice.ReceiverId)) return "Falta la identificación del receptor (cédula, DIMEX o NITE).";
        if (invoice.Kind == "credit" && (invoice.ReferenceClave is null || !Clave.IsMatch(invoice.ReferenceClave)))
            return "La nota de crédito necesita la clave de 50 dígitos de la factura que corrige.";
        if (invoice.SaleCondition is not ("01" or "02")) return "La condición de venta debe ser contado (01) o crédito (02).";
        if (invoice.SaleCondition == "02" && invoice.CreditDays is not > 0) return "La venta a crédito necesita un plazo en días mayor a cero.";
        if (invoice.Kind == "credit" && !string.IsNullOrEmpty(invoice.ReferenceCode) && !ReferenceCodes.Any(c => c.Id == invoice.ReferenceCode))
            return "El motivo de la nota de crédito no es un código válido.";
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            if (!Cabys.IsMatch(line.Cabys)) return $"La línea {i + 1} necesita un código CABYS de 13 dígitos.";
            if (line.Quantity <= 0) return $"La línea {i + 1} debe tener cantidad mayor a cero.";
        }
        return null;
    }
}
