using System.Text.Json;
using Dana.Data;
using Dana.Models;
using Dana.Services;
using Dana.Services.Invoicing;
using Microsoft.Extensions.DependencyInjection;

namespace Dana.Tests;

/// <summary>Notas de crédito, condición de venta y anulación. Las reglas puras no necesitan MongoDB; las demás sí.</summary>
[Collection("mongo")]
public class Phase0InvoicingTests
{
    private const string Clave50 = "50601010100310112345600100001010000000001100000001";

    private readonly MongoFixture _f;
    public Phase0InvoicingTests(MongoFixture f) { _f = f; }

    private bool Skip => !_f.Available;
    private IRepository<ElectronicInvoice> Repo => _f.Get<IRepository<ElectronicInvoice>>();

    // --- Ruta por tipo de comprobante ---

    [Fact]
    public void RouteFor_CreditNoteUsesNotaCreditoEndpoint() =>
        Assert.Equal("/comprobante/nota-credito/enviar", SendaInvoiceProvider.RouteFor(CreditNote(113m)));

    [Fact]
    public void RouteFor_InvoiceUsesFacturaEndpoint() =>
        Assert.Equal("/comprobante/factura/enviar", SendaInvoiceProvider.RouteFor(ValidInvoice()));

    // --- Payload de la nota de crédito ---

    [Fact]
    public void CreditNotePayload_ReferencesOriginalInvoiceWithCodeAnula()
    {
        var r = PayloadOf(CreditNote(113m)).GetProperty("informacionReferencia");
        Assert.Equal(1, r.GetArrayLength());
        var first = r[0];
        Assert.Equal("01", first.GetProperty("tipoDoc").GetString());
        Assert.Equal(Clave50, first.GetProperty("numero").GetString());
        Assert.Equal("2026-07-16T18:00:00Z", first.GetProperty("fechaEmision").GetString());
        Assert.Equal("01", first.GetProperty("codigo").GetString());
        Assert.Equal("Anulación por error", first.GetProperty("razon").GetString());
    }

    [Fact]
    public void CreditNotePayload_UsesCorrigeMontoForPartialSameMonth()
    {
        var first = PayloadOf(CreditNote(200m)).GetProperty("informacionReferencia")[0];
        Assert.Equal("02", first.GetProperty("codigo").GetString());
    }

    [Fact]
    public void CreditNotePayload_SuggestsCodes13And14ForPriorMonth()
    {
        var august = new DateTime(2026, 8, 3, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("13", PayloadOf(CreditNote(113m), august).GetProperty("informacionReferencia")[0].GetProperty("codigo").GetString());
        Assert.Equal("14", PayloadOf(CreditNote(200m), august).GetProperty("informacionReferencia")[0].GetProperty("codigo").GetString());
    }

    [Fact]
    public void CreditNotePayload_UsesManuallyChosenReferenceCode()
    {
        var note = CreditNote(113m);
        note.ReferenceCode = "06";
        Assert.Equal("06", PayloadOf(note).GetProperty("informacionReferencia")[0].GetProperty("codigo").GetString());
    }

    [Fact]
    public void CreditNotePayload_TruncatesReasonTo180Characters()
    {
        var note = CreditNote(113m);
        note.Notes = new string('x', 250);
        var razon = PayloadOf(note).GetProperty("informacionReferencia")[0].GetProperty("razon").GetString();
        Assert.Equal(180, razon!.Length);
    }

    [Fact]
    public void SuggestReferenceCode_SameMonthUsesAnulaOrCorrigeMonto()
    {
        var now = new DateTime(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("01", InvoiceService.SuggestReferenceCode(CreditNote(113m), now));
        Assert.Equal("02", InvoiceService.SuggestReferenceCode(CreditNote(200m), now));
    }

    [Fact]
    public void SuggestReferenceCode_PriorMonthUsesCodes13And14()
    {
        var now = new DateTime(2026, 8, 3, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("13", InvoiceService.SuggestReferenceCode(CreditNote(113m), now));
        Assert.Equal("14", InvoiceService.SuggestReferenceCode(CreditNote(200m), now));
    }

    [Fact]
    public void SuggestReferenceCode_ComparesMonthInCostaRicaTime()
    {
        // 1 de marzo 03:00 UTC = 28 de febrero 21:00 en Costa Rica: la factura es de febrero.
        var now = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("13", InvoiceService.SuggestReferenceCode(CreditNote(113m, new DateTime(2026, 3, 1, 3, 0, 0, DateTimeKind.Utc)), now));
        // La misma hora sin zona se toma como UTC, así que también es febrero.
        Assert.Equal("13", InvoiceService.SuggestReferenceCode(CreditNote(113m, new DateTime(2026, 3, 1, 3, 0, 0)), now));
        // 1 de marzo 07:00 UTC = 1 de marzo 01:00 en Costa Rica: es de marzo.
        Assert.Equal("01", InvoiceService.SuggestReferenceCode(CreditNote(113m, new DateTime(2026, 3, 1, 7, 0, 0, DateTimeKind.Utc)), new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Validate_CreditNoteReferenceCodeMustBeInCatalog()
    {
        var note = CreditNote(113m);
        note.ReferenceCode = "03";
        Assert.Contains("código válido", InvoiceService.Validate(note));
        note.ReferenceCode = "";   // equivale a automático
        Assert.Null(InvoiceService.Validate(note));
        foreach (var c in InvoiceService.ReferenceCodes)
        {
            note.ReferenceCode = c.Id;
            Assert.Null(InvoiceService.Validate(note));
        }
    }

    [Fact]
    public void CreditNotePayload_TreatsUnspecifiedDateAsUtc()
    {
        var first = PayloadOf(CreditNote(113m, new DateTime(2026, 7, 16, 18, 0, 0))).GetProperty("informacionReferencia")[0];
        Assert.Equal("2026-07-16T18:00:00Z", first.GetProperty("fechaEmision").GetString());
    }

    [Fact]
    public void CreditNotePayload_DefaultsReasonWhenNotesAreEmpty()
    {
        var note = CreditNote(113m);
        note.Notes = " ";
        var first = PayloadOf(note).GetProperty("informacionReferencia")[0];
        Assert.Equal("Nota de crédito", first.GetProperty("razon").GetString());
    }

    // --- Payload de contado y de crédito ---

    [Fact]
    public void CashSalePayload_IsContadoWithoutTermsOrReferences()
    {
        var p = PayloadOf(ValidInvoice());
        Assert.Equal("01", p.GetProperty("condicionVenta").GetString());
        Assert.False(p.TryGetProperty("plazoCredito", out _));
        Assert.False(p.TryGetProperty("informacionReferencia", out _));
    }

    [Fact]
    public void CreditSalePayload_SendsPlazoAsText()
    {
        var inv = ValidInvoice();
        inv.SaleCondition = "02";
        inv.CreditDays = 30;
        var p = PayloadOf(inv);
        Assert.Equal("02", p.GetProperty("condicionVenta").GetString());
        Assert.Equal("30", p.GetProperty("plazoCredito").GetString());
    }

    // --- Validate: reglas nuevas ---

    [Fact]
    public void Validate_CreditNoteNeedsFiftyDigitReferenceClave()
    {
        foreach (var clave in new string?[] { null, "", "12345", new string('1', 49) + "a", new string('1', 51) })
        {
            var note = CreditNote(113m);
            note.ReferenceClave = clave;
            Assert.NotNull(InvoiceService.Validate(note));
        }
        Assert.Null(InvoiceService.Validate(CreditNote(113m)));
    }

    [Fact]
    public void Validate_SaleConditionIsCashOrCredit()
    {
        var inv = ValidInvoice();
        inv.SaleCondition = "03";
        Assert.NotNull(InvoiceService.Validate(inv));
        inv.SaleCondition = "01";
        Assert.Null(InvoiceService.Validate(inv));
    }

    [Fact]
    public void Validate_CreditSaleNeedsPositiveDays()
    {
        var inv = ValidInvoice();
        inv.SaleCondition = "02";
        inv.CreditDays = null;
        Assert.Contains("plazo", InvoiceService.Validate(inv));
        inv.CreditDays = 0;
        Assert.Contains("plazo", InvoiceService.Validate(inv));
        inv.CreditDays = 30;
        Assert.Null(InvoiceService.Validate(inv));
    }

    // --- Con MongoDB ---

    [Fact]
    public async Task CancelAsync_OnlyDraftAndRejectedCanBeCancelled()
    {
        if (Skip) return;
        var svc = _f.Get<InvoiceService>();
        var draft = await InsertAsync("draft");
        var rejected = await InsertAsync("rejected", Clave50);
        var accepted = await InsertAsync("accepted", Clave50);
        var submitted = await InsertAsync("submitted", Clave50);
        var acceptedNote = await InsertAsync("accepted", Clave50, "credit");

        Assert.True((await svc.CancelAsync(draft.Id!)).Ok);
        Assert.True((await svc.CancelAsync(rejected.Id!)).Ok);

        var a = await svc.CancelAsync(accepted.Id!);
        Assert.False(a.Ok);
        Assert.Contains("emita una nota de crédito", a.Error);

        var s = await svc.CancelAsync(submitted.Id!);
        Assert.False(s.Ok);
        Assert.Contains("Espere la respuesta de Hacienda", s.Error);

        var n = await svc.CancelAsync(acceptedNote.Id!);
        Assert.False(n.Ok);
        Assert.Contains("nota de crédito aceptada no se puede anular", n.Error);

        Assert.Equal("cancelled", (await Repo.GetByIdAsync(draft.Id))!.Status);
        Assert.Equal("cancelled", (await Repo.GetByIdAsync(rejected.Id))!.Status);
        Assert.Equal("accepted", (await Repo.GetByIdAsync(accepted.Id))!.Status);
    }

    [Fact]
    public async Task CreditNote_CopiesConditionAndReferenceFromInvoice()
    {
        if (Skip) return;
        var inv = await InsertAsync("accepted", Clave50);
        inv.SaleCondition = "02";
        inv.CreditDays = 45;
        inv.IssuedAt = new DateTime(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);
        await Repo.UpdateAsync(inv);

        var (note, error) = await _f.Get<InvoiceService>().CreateCreditNoteAsync(inv.Id!);
        Assert.Null(error);
        var saved = (await Repo.GetByIdAsync(note!.Id))!;
        Assert.Equal("02", saved.SaleCondition);
        Assert.Equal(45, saved.CreditDays!.Value);
        Assert.Equal(Clave50, saved.ReferenceClave);
        Assert.Equal(inv.IssuedAt!.Value, saved.ReferenceDate!.Value);
        Assert.Equal(inv.Total, saved.ReferenceTotal!.Value);
    }

    [Fact]
    public async Task CreditNote_SecondNoteAllowedOnlyAfterPreviousIsRejected()
    {
        if (Skip) return;
        var svc = _f.Get<InvoiceService>();
        var inv = await InsertAsync("accepted", Clave50);

        var first = await svc.CreateCreditNoteAsync(inv.Id!);
        Assert.NotNull(first.Note);

        var second = await svc.CreateCreditNoteAsync(inv.Id!);
        Assert.Null(second.Note);
        Assert.NotNull(second.Error);

        first.Note!.Status = "rejected";
        await Repo.UpdateAsync(first.Note);

        var third = await svc.CreateCreditNoteAsync(inv.Id!);
        Assert.Null(third.Error);
        Assert.NotNull(third.Note);
    }

    [Fact]
    public async Task SubmitAsync_CompletesReferenceOfOldDraftNoteFromOriginal()
    {
        if (Skip) return;
        var settings = _f.Get<SettingsService>();
        var app = await settings.GetAsync();
        var previous = app.Integrations.Sandbox;
        app.Integrations.Sandbox = true;
        await settings.SaveAsync(app);
        try
        {
            var original = await InsertAsync("accepted", Clave50);
            // Nota creada antes de guardar la referencia: solo tiene ReferenceId.
            var old = new ElectronicInvoice { Kind = "credit", ReferenceId = original.Id, Status = "draft", ReceiverName = "Cliente de prueba", ReceiverId = "3101000000", Lines = ValidInvoice().Lines, Provider = "Senda" };
            await Repo.InsertAsync(old);

            var (ok, error) = await _f.Get<InvoiceService>().SubmitAsync(old.Id!);
            Assert.True(ok, error);

            var saved = (await Repo.GetByIdAsync(old.Id))!;
            Assert.Equal("submitted", saved.Status);
            Assert.Equal(Clave50, saved.ReferenceClave);
            Assert.Equal(original.Total, saved.ReferenceTotal!.Value);
            Assert.NotNull(saved.IssuedAt);
        }
        finally
        {
            app.Integrations.Sandbox = previous;
            await settings.SaveAsync(app);
        }
    }

    [Fact]
    public async Task InvoiceInstallment_FutureDueDateIsCreditAndTodayIsCash()
    {
        if (Skip) return;
        var plans = _f.Get<IRepository<PaymentPlan>>();
        var today = DateTime.UtcNow.Date;
        var plan = new PaymentPlan
        {
            Title = "Plan de prueba " + Guid.NewGuid().ToString("N")[..8], Currency = "CRC", TotalAmount = 226m,
            Installments = [new Installment { Label = "A plazo", DueDate = today.AddDays(30), Amount = 113m }, new Installment { Label = "Hoy", DueDate = today, Amount = 113m }],
        };
        await plans.InsertAsync(plan);

        var svc = _f.Get<PaymentPlanService>();
        var (ok1, e1) = await svc.InvoiceInstallmentAsync(plan.Id!, 0, "Test");
        Assert.True(ok1, e1);
        var (ok2, e2) = await svc.InvoiceInstallmentAsync(plan.Id!, 1, "Test");
        Assert.True(ok2, e2);

        var saved = (await plans.GetByIdAsync(plan.Id))!;
        var credit = (await Repo.GetByIdAsync(saved.Installments[0].InvoiceId))!;
        var cash = (await Repo.GetByIdAsync(saved.Installments[1].InvoiceId))!;
        Assert.Equal("02", credit.SaleCondition);
        Assert.Equal(30, credit.CreditDays!.Value);
        Assert.Equal("01", cash.SaleCondition);
        Assert.Null(cash.CreditDays);
    }

    [Fact]
    public async Task PartialCreditNotes_AllowedUntilInvoiceTotalIsReached()
    {
        if (Skip) return;
        await WithSandboxAsync(async () =>
        {
            var svc = _f.Get<InvoiceService>();
            var inv = await InsertAsync("accepted", Clave50);   // total 113

            // Primera parcial (50) aceptada por Hacienda.
            var first = (await svc.CreateCreditNoteAsync(inv.Id!)).Note!;
            first.Lines = [Line(50m)];
            first.Status = "accepted";
            await Repo.UpdateAsync(first);

            // Con saldo disponible se crea otra, pero mientras esté en borrador no se crea una tercera.
            var second = await svc.CreateCreditNoteAsync(inv.Id!);
            Assert.Null(second.Error);
            var secondNote = second.Note!;
            Assert.NotNull((await svc.CreateCreditNoteAsync(inv.Id!)).Error);

            // El saldo es 113 - 50 = 63: 70 se rechaza y el mensaje dice el saldo.
            secondNote.Lines = [Line(70m)];
            await Repo.UpdateAsync(secondNote);
            var over = await svc.SubmitAsync(secondNote.Id!);
            Assert.False(over.Ok);
            Assert.Contains("63", over.Error);

            // 63 sí cabe.
            secondNote.Lines = [Line(63m)];
            await Repo.UpdateAsync(secondNote);
            var sent = await svc.SubmitAsync(secondNote.Id!);
            Assert.True(sent.Ok, sent.Error);
            Assert.Equal("submitted", (await Repo.GetByIdAsync(secondNote.Id))!.Status);

            // Aceptada, acredita el total: ya no se crean más notas.
            var saved = (await Repo.GetByIdAsync(secondNote.Id))!;
            saved.Status = "accepted";
            await Repo.UpdateAsync(saved);
            var extra = await svc.CreateCreditNoteAsync(inv.Id!);
            Assert.Null(extra.Note);
            Assert.Contains("totalidad", extra.Error);
        });
    }

    // --- Ayudas ---

    private async Task WithSandboxAsync(Func<Task> body)
    {
        var settings = _f.Get<SettingsService>();
        var app = await settings.GetAsync();
        var previous = app.Integrations.Sandbox;
        app.Integrations.Sandbox = true;
        await settings.SaveAsync(app);
        try { await body(); }
        finally
        {
            app.Integrations.Sandbox = previous;
            await settings.SaveAsync(app);
        }
    }

    private static InvoiceLine Line(decimal price) => new() { Cabys = "8311100000100", Description = "Parcial", Quantity = 1, UnitPrice = price, TaxRate = 0m };

    private async Task<ElectronicInvoice> InsertAsync(string status, string? clave = null, string kind = "invoice")
    {
        var inv = new ElectronicInvoice
        {
            Status = status, Kind = kind, Clave = clave, Provider = "Senda",
            ReceiverName = "Cliente de prueba", ReceiverId = "3101000000", Lines = ValidInvoice().Lines,
        };
        await Repo.InsertAsync(inv);
        return inv;
    }

    private static JsonElement PayloadOf(ElectronicInvoice inv, DateTime? nowUtc = null)
    {
        var cfg = new SendaSettings { CedulaEmisor = "3101123456", CodigoActividad = "620100", EmisorEmail = "emisor@ejemplo.cr", Provincia = "1", Canton = "01", Distrito = "01", OtrasSenas = "Del parque 100 m norte" };
        var now = nowUtc ?? new DateTime(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(SendaInvoiceProvider.BuildPayload(inv, cfg, new AppSettings(), now)));
        return doc.RootElement.Clone();
    }

    private static ElectronicInvoice CreditNote(decimal referenceTotal, DateTime? referenceDate = null) => new()
    {
        Kind = "credit", ReferenceId = "original", Provider = "Senda", Notes = "Anulación por error",
        ReferenceClave = Clave50, ReferenceDate = referenceDate ?? new DateTime(2026, 7, 16, 18, 0, 0, DateTimeKind.Utc), ReferenceTotal = referenceTotal,
        ReceiverName = "Cliente de prueba", ReceiverId = "3101000000", Lines = ValidInvoice().Lines,
    };

    private static ElectronicInvoice ValidInvoice() => new()
    {
        ReceiverName = "Cliente de prueba",
        ReceiverId = "3101000000",
        Lines = [new InvoiceLine { Cabys = "8311100000100", Description = "Servicio", Quantity = 1, UnitPrice = 100m, TaxRate = 13m }],
    };
}
