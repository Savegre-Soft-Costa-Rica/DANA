using Dana.Services.Accounting;
using MongoDB.Bson.Serialization.Attributes;

namespace Dana.Models;

public static class InvoiceStatuses
{
    public static readonly (string Id, string Label, string Color)[] All =
    [
        ("draft", "Borrador", "#9ca3af"), ("submitted", "Enviada a Hacienda", "#0073ea"), ("accepted", "Aceptada", "#00c875"), ("rejected", "Rechazada", "#e2445c"), ("cancelled", "Anulada", "#fdab3d"),
    ];
    public static (string Id, string Label, string Color) Get(string id) => All.FirstOrDefault(s => s.Id == id, All[0]);
}

/// <summary>Línea de factura. Hacienda exige el código CABYS (13 dígitos) en cada línea.</summary>
public class InvoiceLine
{
    public string Cabys { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Quantity { get; set; } = 1;
    public string Unit { get; set; } = "Unid";
    public decimal UnitPrice { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal TaxRate { get; set; } = 13m;

    public decimal Subtotal => Math.Round(Quantity * UnitPrice * (1 - DiscountPercent / 100m), 2);
    public decimal Tax => Math.Round(Subtotal * TaxRate / 100m, 2);
    public decimal Total => Subtotal + Tax;
}

/// <summary>Factura electrónica emitida a través de un proveedor autorizado por Hacienda.</summary>
public class ElectronicInvoice : Entity
{
    public string Status { get; set; } = "draft";
    /// <summary>invoice = factura; credit = nota de crédito (referencia a una factura).</summary>
    public string Kind { get; set; } = "invoice";
    /// <summary>Id de la factura original (para notas de crédito).</summary>
    public string? ReferenceId { get; set; }

    /// <summary>Clave numérica de 50 dígitos que asigna el proveedor al enviar el comprobante.</summary>
    public string? Clave { get; set; }
    public string? ExternalId { get; set; }
    public string Provider { get; set; } = "";
    public string? LastError { get; set; }

    public string? DealId { get; set; }
    public string? QuoteId { get; set; }
    public string? ContactId { get; set; }
    public string? CompanyId { get; set; }

    public string ReceiverName { get; set; } = "";
    /// <summary>Cédula física, jurídica, DIMEX o NITE del receptor.</summary>
    public string ReceiverId { get; set; } = "";
    public string? ReceiverEmail { get; set; }

    public string Currency { get; set; } = "CRC";
    /// <summary>Colones por 1 unidad de <see cref="Currency"/>, fijado al enviar a Hacienda (1 si es CRC).</summary>
    public decimal? ExchangeRate { get; set; }
    public DateTime Date { get; set; } = AccountingDates.Today();
    public string? Notes { get; set; }
    public List<InvoiceLine> Lines { get; set; } = new();

    /// <summary>Condición de venta de Hacienda: "01" contado, "02" crédito.</summary>
    public string SaleCondition { get; set; } = "01";
    /// <summary>Plazo en días; solo aplica cuando la condición de venta es crédito ("02").</summary>
    public int? CreditDays { get; set; }
    /// <summary>Momento en que el proveedor recibió el comprobante (fecha de emisión ante Hacienda).</summary>
    public DateTime? IssuedAt { get; set; }

    /// <summary>Clave de 50 dígitos de la factura que la nota de crédito corrige o anula.</summary>
    public string? ReferenceClave { get; set; }
    public DateTime? ReferenceDate { get; set; }
    public decimal? ReferenceTotal { get; set; }
    /// <summary>Código de referencia de Hacienda elegido a mano; null = el sugerido según fecha y monto.</summary>
    public string? ReferenceCode { get; set; }

    /// <summary>Comprobante emitido con el proveedor de pruebas: no es un documento real ante Hacienda.</summary>
    [BsonIgnore] public bool IsTest => Provider == "sandbox";

    public decimal Subtotal => Lines.Sum(l => l.Subtotal);
    public decimal Tax => Lines.Sum(l => l.Tax);
    public decimal Total => Subtotal + Tax;
}
