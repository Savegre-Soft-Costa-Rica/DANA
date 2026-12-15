using System.Net;
using System.Text;
using System.Text.Json;
using Dana.Models;
using Dana.Services.Integrations;
using Microsoft.Extensions.Logging;

namespace Dana.Tests;

/// <summary>Pagos de Tilopay: un pago solo cuenta si la API de Tilopay lo confirma, no el cuerpo del aviso.</summary>
[Collection("mongo")]
public class Phase0TilopayTests
{
    private readonly MongoFixture _f;
    public Phase0TilopayTests(MongoFixture f) { _f = f; }

    private bool Skip => !_f.Available;

    /// <summary>Respuesta de /consult con una transacción. Los valores se pasan como JSON crudo para probar texto y número.</summary>
    private static string Respuesta(string orden, string codigo, string monto, string moneda) => $$"""
        { "type": "200", "message": "", "response": [ { "orderNumber": "{{orden}}", "amount": {{monto}}, "currency": "{{moneda}}", "code": {{codigo}} } ] }
        """;

    private static PaymentLink EnlaceTilopay(decimal monto = 5.00m, string moneda = "USD") =>
        new() { Provider = "tilopay", Amount = monto, Currency = moneda, Description = "Prueba Tilopay", Status = PaymentStatuses.Pending };

    /// <summary>Simula la API de Tilopay: responde a /login y /consult y cuenta las consultas.</summary>
    private sealed class FakeTilopay : HttpMessageHandler
    {
        private readonly string _consult;
        public int Consults;
        public FakeTilopay(string consult) { _consult = consult; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login")) return Task.FromResult(Json("{\"access_token\":\"token-prueba\"}"));
            if (path.EndsWith("/consult"))
            {
                Interlocked.Increment(ref Consults);
                return Task.FromResult(Json(_consult));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class FakeFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public FakeFactory(HttpMessageHandler handler) { _handler = handler; }
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private TilopayService Servicio(HttpMessageHandler handler) =>
        new(_f.Get<IRepository<PaymentLink>>(), _f.Get<IntegrationService>(), new FakeFactory(handler), _f.Services, _f.Get<ILogger<TilopayService>>());

    /// <summary>Fija el modo de integraciones y Tilopay configurado. Devuelve la función que restaura los ajustes previos.</summary>
    private async Task<Func<Task>> ConfigurarAsync(bool sandbox, bool tilopayActivo)
    {
        var settings = _f.Get<SettingsService>();
        var integrations = _f.Get<IntegrationService>();
        var s = await settings.GetAsync();
        var t = s.Integrations.Tilopay;
        var previo = (s.Integrations.Sandbox, t.Enabled, t.BaseUrl, t.ApiUserProtected, t.ApiPasswordProtected, t.ApiKeyProtected);

        s.Integrations.Sandbox = sandbox;
        t.Enabled = tilopayActivo;
        t.BaseUrl = "https://tilopay.test/api/v1";
        t.ApiUserProtected = integrations.Protect("usuario");
        t.ApiPasswordProtected = integrations.Protect("clave");
        t.ApiKeyProtected = integrations.Protect("llave");
        await settings.SaveAsync(s);

        return async () =>
        {
            (s.Integrations.Sandbox, t.Enabled, t.BaseUrl, t.ApiUserProtected, t.ApiPasswordProtected, t.ApiKeyProtected) = previo;
            await settings.SaveAsync(s);
        };
    }

    [Theory]
    [InlineData("{\"type\":\"200\",\"response\":[]}")]
    [InlineData("{\"type\":\"200\"}")]
    [InlineData("{\"type\":\"200\",\"response\":null}")]
    [InlineData("{\"type\":\"200\",\"response\":\"no es una lista\"}")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"type\":\"200\",\"response\":[{\"orderNumber\":\"tok-1\",\"code\":{},\"amount\":[],\"currency\":null}]}")]
    public void CheckConsult_RespuestaInesperada_NoAprueba(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.NotNull(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_Aprobada_NoDevuelveMotivo()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "\"1\"", "\"5.00\"", "USD"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.Null(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_CodigoDistinto_NoAprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "\"2\"", "\"5.00\"", "USD"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.NotNull(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_OtroMonto_NoAprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "\"1\"", "\"4.99\"", "USD"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.NotNull(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_OtraMoneda_NoAprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "\"1\"", "\"5.00\"", "CRC"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.NotNull(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_MonedaSinDistinguirMayusculas_Aprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "\"1\"", "\"5.00\"", "usd"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.Null(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_OtroOrderNumber_NoAprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("otro-pedido", "\"1\"", "\"5.00\"", "USD"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.NotNull(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public void CheckConsult_CodigoYMontoNumericos_Aprueba()
    {
        using var doc = JsonDocument.Parse(Respuesta("tok-1", "1", "5", "USD"));
        var link = new PaymentLink { Token = "tok-1", Amount = 5.00m, Currency = "USD" };
        Assert.Null(TilopayService.CheckConsult(doc.RootElement, link));
    }

    [Fact]
    public async Task ConfirmAsync_NoMarcaPagadoSiTilopayNoAprueba()
    {
        if (Skip) return;
        var repo = _f.Get<IRepository<PaymentLink>>();
        var link = await repo.InsertAsync(EnlaceTilopay());
        var restaurar = await ConfigurarAsync(sandbox: false, tilopayActivo: true);
        try
        {
            var handler = new FakeTilopay(Respuesta(link.Token, "\"2\"", "\"5.00\"", "USD"));
            var (ok, error) = await Servicio(handler).ConfirmAsync(link, "Test");

            Assert.False(ok);
            Assert.NotNull(error);
            Assert.Equal(1, handler.Consults);
            var guardado = await repo.GetByIdAsync(link.Id);
            Assert.Equal(PaymentStatuses.Pending, guardado!.Status);
            Assert.Null(guardado.PaidAt);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task ConfirmAsync_MarcaPagadoSiTilopayAprueba()
    {
        if (Skip) return;
        var repo = _f.Get<IRepository<PaymentLink>>();
        var link = await repo.InsertAsync(EnlaceTilopay());
        var restaurar = await ConfigurarAsync(sandbox: false, tilopayActivo: true);
        try
        {
            var handler = new FakeTilopay(Respuesta(link.Token, "\"1\"", "\"5.00\"", "USD"));
            var (ok, error) = await Servicio(handler).ConfirmAsync(link, "Test");

            Assert.True(ok);
            Assert.Null(error);
            var guardado = await repo.GetByIdAsync(link.Id);
            Assert.Equal(PaymentStatuses.Paid, guardado!.Status);
            Assert.NotNull(guardado.PaidAt);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task ConfirmAsync_DosConfirmacionesEnParalelo_PagaUnaVez()
    {
        if (Skip) return;
        var repo = _f.Get<IRepository<PaymentLink>>();
        var link = await repo.InsertAsync(EnlaceTilopay());
        var copiaA = await repo.GetByIdAsync(link.Id);
        var copiaB = await repo.GetByIdAsync(link.Id);
        var restaurar = await ConfigurarAsync(sandbox: false, tilopayActivo: true);
        try
        {
            var servicio = Servicio(new FakeTilopay(Respuesta(link.Token, "\"1\"", "\"5.00\"", "USD")));
            var resultados = await Task.WhenAll(servicio.ConfirmAsync(copiaA!, "Test"), servicio.ConfirmAsync(copiaB!, "Test"));

            Assert.True(resultados[0].Ok);
            Assert.True(resultados[1].Ok);
            var guardado = await repo.GetByIdAsync(link.Id);
            Assert.Equal(PaymentStatuses.Paid, guardado!.Status);
            NotNullExactlyOne(copiaA!.PaidAt, copiaB!.PaidAt);
        }
        finally { await restaurar(); }
    }

    /// <summary>Solo una de las dos copias recibe PaidAt: la otra encontró el enlace ya pagado y no aplicó efectos.</summary>
    private static void NotNullExactlyOne(DateTime? a, DateTime? b) =>
        Assert.True((a is null) != (b is null), "PaidAt debe quedar asignado en una sola copia");

    [Fact]
    public async Task PaySandboxAsync_RechazaEnlaceTilopay()
    {
        if (Skip) return;
        var repo = _f.Get<IRepository<PaymentLink>>();
        var link = await repo.InsertAsync(EnlaceTilopay());
        var restaurar = await ConfigurarAsync(sandbox: false, tilopayActivo: true);
        try
        {
            var (ok, error) = await Servicio(new FakeTilopay("{}")).PaySandboxAsync(link, "Ana", null);

            Assert.False(ok);
            Assert.NotNull(error);
            var guardado = await repo.GetByIdAsync(link.Id);
            Assert.Equal(PaymentStatuses.Pending, guardado!.Status);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task PaySandboxAsync_PagaEnlaceDePruebaConSandboxActivo()
    {
        if (Skip) return;
        var repo = _f.Get<IRepository<PaymentLink>>();
        var link = await repo.InsertAsync(new PaymentLink { Provider = "sandbox", Amount = 5.00m, Currency = "USD", Status = PaymentStatuses.Pending });
        var restaurar = await ConfigurarAsync(sandbox: true, tilopayActivo: false);
        try
        {
            var (ok, error) = await Servicio(new FakeTilopay("{}")).PaySandboxAsync(link, "Ana", null);

            Assert.True(ok);
            Assert.Null(error);
            var guardado = await repo.GetByIdAsync(link.Id);
            Assert.Equal(PaymentStatuses.Paid, guardado!.Status);
            Assert.Equal("Ana", guardado.PayerName);
        }
        finally { await restaurar(); }
    }
}
