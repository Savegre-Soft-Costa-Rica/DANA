using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Dana.Data;
using Dana.Models;
using MongoDB.Driver;

namespace Dana.Services.Integrations;

/// <summary>Enlaces de pago con Tilopay. En modo Sandbox (o sin credenciales) se simulan con una
/// página interna /pagar/{token}; con Tilopay configurado se crea el enlace vía su API.</summary>
public class TilopayService
{
    private readonly IRepository<PaymentLink> _links;
    private readonly IntegrationService _integrations;
    private readonly IHttpClientFactory _http;
    private readonly IServiceProvider _sp;
    private readonly ILogger<TilopayService> _logger;

    public TilopayService(IRepository<PaymentLink> links, IntegrationService integrations, IHttpClientFactory http, IServiceProvider sp, ILogger<TilopayService> logger)
    {
        _links = links; _integrations = integrations; _http = http; _sp = sp; _logger = logger;
    }

    public bool Sandbox => _integrations.Sandbox || !_integrations.IsTilopayConfigured;

    public Task<List<PaymentLink>> GetAllAsync() => _links.GetAllAsync();
    public Task<PaymentLink?> GetAsync(string? id) => _links.GetByIdAsync(id);
    public Task<PaymentLink?> FindByTokenAsync(string token) => _links.Collection.Find(l => l.Token == token && l.DeletedAt == null).FirstOrDefaultAsync();

    /// <summary>Crea un enlace de pago. baseUrl = URL pública del sistema (p. ej. https://miempresa.com/).</summary>
    public async Task<PaymentLink> CreateAsync(PaymentLink link, string baseUrl, string by)
    {
        link.CreatedBy = by;
        baseUrl = baseUrl.TrimEnd('/');
        await _links.InsertAsync(link);

        if (Sandbox)
        {
            link.Provider = "sandbox";
            link.Url = $"{baseUrl}/pagar/{link.Token}";
        }
        else
        {
            link.Provider = "tilopay";
            try
            {
                var (url, extId) = await CreateTilopayAsync(link, baseUrl);
                link.Url = url; link.ExternalId = extId;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tilopay: no se pudo crear el enlace");
                link.LastError = "No se pudo crear el enlace en Tilopay: " + ex.Message + ". Puede activar el modo Sandbox para probar.";
            }
        }
        await _links.UpdateAsync(link);
        return link;
    }

    /// <summary>Llamada real a la API de Tilopay (login → crear pago). Ajuste los endpoints a su cuenta.</summary>
    private async Task<(string Url, string? ExternalId)> CreateTilopayAsync(PaymentLink link, string baseUrl)
    {
        var cfg = _integrations.Current.Tilopay;
        var api = (cfg.BaseUrl ?? "https://app.tilopay.com/api/v1").TrimEnd('/');
        var client = _http.CreateClient("integrations");
        var token = await LoginAsync(client, api);

        // 2) Crear el pago / enlace
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{api}/processPayment");
        req.Headers.Authorization = new("Bearer", token);
        req.Content = JsonContent.Create(new
        {
            key = _integrations.TilopayKey,
            amount = link.Amount,
            currency = link.Currency,
            orderNumber = link.Token,
            description = link.Description,
            billToEmail = link.PayerEmail,
            billToName = link.PayerName,
            returnUrl = $"{baseUrl}/pagar/{link.Token}?ret=1",
            webhook = $"{baseUrl}/api/tilopay/webhook"
        });
        using var payRes = await client.SendAsync(req);
        payRes.EnsureSuccessStatusCode();
        using var payDoc = JsonDocument.Parse(await payRes.Content.ReadAsStringAsync());
        var url = payDoc.RootElement.TryGetProperty("url", out var u) ? u.GetString()
                : payDoc.RootElement.TryGetProperty("paymentURL", out var u2) ? u2.GetString() : null;
        var extId = payDoc.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
        if (string.IsNullOrEmpty(url)) throw new InvalidOperationException("Tilopay no devolvió la URL del pago.");
        return (url, extId);
    }

    /// <summary>Obtiene el token de acceso de la API de Tilopay (login).</summary>
    private async Task<string> LoginAsync(HttpClient client, string api)
    {
        using var loginRes = await client.PostAsJsonAsync($"{api}/login", new
        {
            apiuser = _integrations.TilopayUser,
            password = _integrations.TilopayPassword,
            key = _integrations.TilopayKey
        });
        loginRes.EnsureSuccessStatusCode();
        using var loginDoc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
        var token = loginDoc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString()
                  : loginDoc.RootElement.TryGetProperty("token", out var t2) ? t2.GetString() : null;
        if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Tilopay no devolvió un token de acceso.");
        return token;
    }

    /// <summary>
    /// Interpreta la respuesta de /consult. Devuelve null si Tilopay tiene una transacción aprobada de este
    /// pedido con el mismo monto y moneda; si no, el motivo. No lanza excepciones por un JSON inesperado.
    /// </summary>
    public static string? CheckConsult(JsonElement root, PaymentLink link)
    {
        if (root.ValueKind != JsonValueKind.Object) return "La respuesta de Tilopay no es válida.";
        if (Num(root, "type") is { } type && type != 200) return $"Tilopay respondió con error ({type}).";

        var reason = "Tilopay no tiene ninguna transacción para este pedido.";
        if (!root.TryGetProperty("response", out var items) || items.ValueKind != JsonValueKind.Array) return reason;

        foreach (var tx in items.EnumerateArray())
        {
            if (tx.ValueKind != JsonValueKind.Object || Text(tx, "orderNumber") != link.Token) continue;
            if (Num(tx, "code") != 1) { reason = "Tilopay no aprobó la transacción."; continue; }
            if (Num(tx, "amount") is not { } amount || amount.ToString("F2", CultureInfo.InvariantCulture) != link.Amount.ToString("F2", CultureInfo.InvariantCulture))
            { reason = "El monto de Tilopay no coincide con el enlace."; continue; }
            if (!string.Equals(Text(tx, "currency"), link.Currency, StringComparison.OrdinalIgnoreCase))
            { reason = "La moneda de Tilopay no coincide con el enlace."; continue; }
            return null;
        }
        return reason;
    }

    // Tilopay devuelve algunos campos como texto y otros como número según el caso.
    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetDecimal(out var n) ? n : null;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    /// <summary>
    /// Confirma un pago real consultando a Tilopay. El aviso (webhook) o el retorno del cliente no son de fiar:
    /// solo se marca como pagado si la API confirma la transacción.
    /// </summary>
    public async Task<(bool Ok, string? Error)> ConfirmAsync(PaymentLink link, string by)
    {
        if (link.Status == PaymentStatuses.Paid) return (true, null);
        if (link.IsTest) return (false, "Es un pago de prueba: no se confirma con Tilopay.");
        if (link.Status != PaymentStatuses.Pending)
        {
            _logger.LogWarning("Tilopay: se intentó confirmar el enlace {Token} en estado {Status}", link.Token, link.Status);
            return (false, "Este enlace ya no está pendiente de pago.");
        }
        if (!_integrations.IsTilopayConfigured) return (false, "Tilopay no está configurado.");

        try
        {
            var api = (_integrations.Current.Tilopay.BaseUrl ?? "https://app.tilopay.com/api/v1").TrimEnd('/');
            var client = _http.CreateClient("integrations");
            var token = await LoginAsync(client, api);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{api}/consult");
            req.Headers.Authorization = new("Bearer", token);
            req.Content = JsonContent.Create(new { key = _integrations.TilopayKey, orderNumber = link.Token, merchantId = "" });
            using var res = await client.SendAsync(req);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());

            var reason = CheckConsult(doc.RootElement, link);
            if (reason is not null)
            {
                _logger.LogInformation("Tilopay: pago del enlace {Token} no confirmado: {Reason}", link.Token, reason);
                return (false, reason);
            }
            await MarkPaidAsync(link, link.PayerName, link.PayerEmail, by);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tilopay: no se pudo consultar el pago del enlace {Token}", link.Token);
            return (false, "No se pudo consultar el pago con Tilopay. Intente de nuevo más tarde.");
        }
    }

    /// <summary>Pago simulado del modo de pruebas. Solo para enlaces de prueba mientras el Sandbox está activo.</summary>
    public async Task<(bool Ok, string? Error)> PaySandboxAsync(PaymentLink link, string? name, string? email)
    {
        if (!link.IsTest || !Sandbox) return (false, "Este enlace no admite pago de prueba.");
        if (!link.IsPayable) return (false, "Este enlace ya no está disponible para pagar.");
        await MarkPaidAsync(link, name, email, name ?? "Cliente");
        return (true, null);
    }

    /// <summary>Marca el enlace como pagado y aplica efectos (nota en la negociación, cotización aceptada, aviso).</summary>
    private async Task MarkPaidAsync(PaymentLink link, string? payerName, string? payerEmail, string by = "Pago")
    {
        // Actualización condicionada: si otro aviso ya lo pagó, no hay efectos por duplicado.
        var now = DateTime.UtcNow;
        var name = link.PayerName ?? payerName;
        var email = link.PayerEmail ?? payerEmail;
        var res = await _links.Collection.UpdateOneAsync(
            l => l.Id == link.Id && l.Status == PaymentStatuses.Pending,
            Builders<PaymentLink>.Update.Set(l => l.Status, PaymentStatuses.Paid).Set(l => l.PaidAt, now)
                .Set(l => l.PayerName, name).Set(l => l.PayerEmail, email).Set(l => l.UpdatedAt, now));
        if (res.ModifiedCount == 0) return;
        link.Status = PaymentStatuses.Paid;
        link.PaidAt = now;
        link.PayerName = name;
        link.PayerEmail = email;
        link.UpdatedAt = now;

        var prueba = link.IsTest ? " (prueba)" : "";
        try { await _sp.GetRequiredService<Dana.Services.Accounting.AccountingService>().TryPostPaymentAsync(link, by); } catch { }

        try
        {
            var activities = _sp.GetRequiredService<ActivityService>();
            if (link.DealId is not null)
            {
                var deal = await _sp.GetRequiredService<IRepository<Deal>>().GetByIdAsync(link.DealId);
                if (deal is not null)
                    await activities.LogAsync("deal", deal.Id!, deal.Title, ActivityKinds.System, $"💳 Pago recibido{prueba}: {link.Amount:N2} {link.Currency}" + (string.IsNullOrEmpty(payerName) ? "" : $" ({payerName})"), by);
            }
            if (link.LeadId is not null)
            {
                var lead = await _sp.GetRequiredService<IRepository<Lead>>().GetByIdAsync(link.LeadId);
                if (lead is not null)
                    await activities.LogAsync("lead", lead.Id!, lead.Title, ActivityKinds.System, $"💳 Pago recibido{prueba}: {link.Amount:N2} {link.Currency}" + (string.IsNullOrEmpty(payerName) ? "" : $" ({payerName})"), by);
            }
            if (link.QuoteId is not null)
            {
                var quote = await _sp.GetRequiredService<QuoteService>().GetAsync(link.QuoteId);
                if (quote is not null && quote.Status != "accepted")
                    await _sp.GetRequiredService<QuoteService>().SetStatusAsync(quote, "accepted", by);
            }
            // Avisar al responsable de la negociación, si lo hay
            var notify = _sp.GetRequiredService<NotificationService>();
            if (link.DealId is not null)
            {
                var deal = await _sp.GetRequiredService<IRepository<Deal>>().GetByIdAsync(link.DealId);
                if (!string.IsNullOrEmpty(deal?.AssignedTo))
                    await notify.NotifyAsync(deal.AssignedTo, NotificationKinds.System, $"💳 Pago recibido{prueba} ({link.Amount:N2} {link.Currency}) de {link.Description}", $"deals/{deal.Id}", "Pagos");
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Tilopay: efectos del pago fallaron"); }
    }
}
