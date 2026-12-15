using Dana.Models;
using Dana.Services;
using Dana.Services.Accounting;

namespace Dana.Tests;

/// <summary>Contabilidad: permisos en el servicio e integridad de asientos, anulaciones y pendientes de posteo.
/// Cada prueba usa cuentas con código único: la base de pruebas se comparte.</summary>
[Collection("mongo")]
public class Phase0AccountingTests
{
    private readonly MongoFixture _f;
    public Phase0AccountingTests(MongoFixture f) { _f = f; }

    private bool Skip => !_f.Available;

    private AccountingService Svc => _f.Get<AccountingService>();
    private IRepository<Account> Cuentas => _f.Get<IRepository<Account>>();
    private IRepository<User> Usuarios => _f.Get<IRepository<User>>();

    private static readonly AccountingActor Admin = new("Admin de prueba", true);
    private static readonly AccountingActor SinPermiso = new("Usuario de prueba", false);

    private static string Unico(string prefijo) => prefijo + "-" + Guid.NewGuid().ToString("N")[..8];

    private async Task<Account> CuentaAsync(bool postable = true, bool activa = true)
    {
        var acc = new Account { Code = Unico("T"), Name = "Cuenta de prueba", Type = AccountType.Activo, IsPostable = postable, IsActive = activa };
        await Cuentas.InsertAsync(acc);
        return acc;
    }

    private async Task<User> UsuarioAsync(string nombre, string rol, bool activo = true)
    {
        var u = new User { Email = Unico("u") + "@prueba.test", Name = nombre, Role = rol, IsActive = activo };
        await Usuarios.InsertAsync(u);
        return u;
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

    private async Task<ElectronicInvoice> FacturaAsync(string provider, string status = "accepted")
    {
        var inv = new ElectronicInvoice
        {
            Provider = provider, Status = status, Kind = "invoice", ReceiverName = "Cliente de prueba", Date = DateTime.UtcNow.Date,
            Lines = new List<InvoiceLine> { new() { Description = "Servicio", UnitPrice = 100m, TaxRate = 13m } },
        };
        await _f.Get<IRepository<ElectronicInvoice>>().InsertAsync(inv);
        return inv;
    }

    private async Task<PaymentLink> CobroAsync(string provider, decimal monto)
    {
        var link = new PaymentLink { Provider = provider, Amount = monto, Currency = "USD", Description = "Cobro de prueba", Status = PaymentStatuses.Paid, PaidAt = DateTime.UtcNow };
        await _f.Get<IRepository<PaymentLink>>().InsertAsync(link);
        return link;
    }

    /// <summary>Apunta el posteo automático a las cuentas indicadas. Devuelve la función que restaura los ajustes previos.</summary>
    private async Task<Func<Task>> MapaAsync(bool autoPost, string banco, string cobrar, string ventas, string iva)
    {
        var settings = _f.Get<SettingsService>();
        var s = await settings.GetAsync();
        var m = s.Accounting;
        var previo = (m.AutoPost, m.BankAccount, m.ReceivableAccount, m.SalesAccount, m.VatPayableAccount);
        m.AutoPost = autoPost;
        m.BankAccount = banco; m.ReceivableAccount = cobrar; m.SalesAccount = ventas; m.VatPayableAccount = iva;
        await settings.SaveAsync(s);

        return async () =>
        {
            (m.AutoPost, m.BankAccount, m.ReceivableAccount, m.SalesAccount, m.VatPayableAccount) = previo;
            await settings.SaveAsync(s);
        };
    }

    // ---------- 1. Permiso en el servicio ----------

    [Fact]
    public async Task SoloAdministradoresActivosPuedenEscribir()
    {
        if (Skip) return;
        var users = _f.Get<AccountingAccess>();
        var admin = Unico("Admin");
        await UsuarioAsync(admin, Roles.Admin);
        Assert.True((await users.ForUserAsync(admin)).CanWrite, "un administrador activo debe poder escribir");

        var usuario = Unico("Usuario");
        await UsuarioAsync(usuario, Roles.User);
        Assert.False((await users.ForUserAsync(usuario)).CanWrite, "un usuario normal no debe poder escribir");
        Assert.False((await users.ForUserAsync(Unico("Inexistente"))).CanWrite, "un nombre sin usuario no debe poder escribir");
        Assert.False((await users.ForUserAsync(null)).CanWrite, "sin nombre no hay permiso");
    }

    [Fact]
    public async Task AgenteConNombreDeAdministradorNoPuedeEscribir()
    {
        if (Skip) return;
        var nombre = Unico("Ana");
        await UsuarioAsync(nombre, Roles.Admin);
        // El agente actúa como "Nombre (agente)": no es un usuario, aunque exista un administrador con el nombre base.
        Assert.False((await _f.Get<AccountingAccess>().ForUserAsync(nombre + " (agente)")).CanWrite);
    }

    [Fact]
    public async Task HomonimoNoAdministradorBloqueaElPermiso()
    {
        if (Skip) return;
        var nombre = Unico("Carlos");
        await UsuarioAsync(nombre, Roles.Admin);
        await UsuarioAsync(nombre, Roles.User);
        Assert.False((await _f.Get<AccountingAccess>().ForUserAsync(nombre)).CanWrite, "un homónimo no administrador no debe heredar el permiso");
    }

    [Fact]
    public async Task HomonimoInactivoNoCuentaParaElPermiso()
    {
        if (Skip) return;
        var nombre = Unico("Lucia");
        await UsuarioAsync(nombre, Roles.Admin);
        await UsuarioAsync(nombre, Roles.User, activo: false);
        Assert.True((await _f.Get<AccountingAccess>().ForUserAsync(nombre)).CanWrite, "solo cuentan los usuarios activos");
    }

    [Fact]
    public async Task SinPermisoNingunaEscrituraContableSeGuarda()
    {
        if (Skip) return;
        var svc = Svc;

        var nueva = new Account { Code = Unico("N"), Name = "No debe guardarse", IsPostable = true };
        var (okCuenta, errCuenta) = await svc.SaveAccountAsync(nueva, SinPermiso);
        Assert.False(okCuenta);
        Assert.Equal(AccountingAccess.Denied, errCuenta);
        Assert.Empty(await Cuentas.FindAsync(a => a.Code == nueva.Code));

        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var borrador = AsientoEquilibrado(a.Code, b.Code);
        Assert.True((await svc.SaveDraftAsync(borrador, Admin)).Ok);
        Assert.Equal(AccountingAccess.Denied, (await svc.PostAsync(borrador.Id!, SinPermiso)).Error);
        Assert.Equal(AccountingAccess.Denied, (await svc.ReverseAsync(borrador.Id!, null, SinPermiso)).Error);
        Assert.Equal(AccountingAccess.Denied, (await svc.DeleteDraftAsync(borrador.Id!, SinPermiso)).Error);
        Assert.Equal(AccountingAccess.Denied, (await svc.SaveDraftAsync(AsientoEquilibrado(a.Code, b.Code), SinPermiso)).Error);
        Assert.Equal("draft", (await svc.GetEntryAsync(borrador.Id))!.Status);
        Assert.NotNull(await svc.GetEntryAsync(borrador.Id));

        var (sembrados, errSembrar) = await svc.SeedChartOfAccountsAsync(SinPermiso);
        Assert.Equal(0, sembrados);
        Assert.Equal(AccountingAccess.Denied, errSembrar);

        var factura = await FacturaAsync("senda");
        var cobro = await CobroAsync("tilopay", 5m);
        Assert.Equal(AccountingAccess.Denied, (await svc.PostInvoiceAsync(factura, SinPermiso)).Error);
        Assert.Equal(AccountingAccess.Denied, (await svc.PostPaymentAsync(cobro, SinPermiso)).Error);
        Assert.Equal(AccountingAccess.Denied, (await svc.PostPendingAsync("invoice", factura.Id!, SinPermiso)).Error);
    }

    [Fact]
    public async Task GuardaQuienHizoElCambio()
    {
        if (Skip) return;
        var cuenta = new Account { Code = Unico("A"), Name = "Auditada", IsPostable = true };
        var (ok, _) = await Svc.SaveAccountAsync(cuenta, new AccountingActor("Lucía Prueba", true));
        Assert.True(ok);
        Assert.Equal("Lucía Prueba", cuenta.CreatedBy);
        Assert.Equal("Lucía Prueba", cuenta.UpdatedBy);
    }

    // ---------- 2. Integridad ----------

    [Fact]
    public async Task PostAsyncRechazaCuentasInexistentesInactivasOTitulos()
    {
        if (Skip) return;
        var valida = await CuentaAsync();
        var inactiva = await CuentaAsync(activa: false);
        var titulo = await CuentaAsync(postable: false);
        var inexistente = Unico("NO");
        var entrada = new JournalEntry
        {
            Description = "Cuentas inválidas",
            Lines = new List<JournalLine>
            {
                new() { AccountCode = valida.Code, Debit = 10m },
                new() { AccountCode = inactiva.Code, Credit = 4m },
                new() { AccountCode = titulo.Code, Credit = 3m },
                new() { AccountCode = inexistente, Credit = 3m },
            },
        };
        Assert.True((await Svc.SaveDraftAsync(entrada, Admin)).Ok);

        var (ok, error) = await Svc.PostAsync(entrada.Id!, Admin);
        Assert.False(ok);
        Assert.Contains(inactiva.Code, error);
        Assert.Contains("inactiva", error);
        Assert.Contains(titulo.Code, error);
        Assert.Contains("título", error);
        Assert.Contains(inexistente, error);
        Assert.Contains("no existe", error);
        Assert.Equal("draft", (await Svc.GetEntryAsync(entrada.Id))!.Status);
    }

    [Fact]
    public async Task PostAutomaticoRespetaCuentasYPartidaDoble()
    {
        if (Skip) return;
        var banco = await CuentaAsync(activa: false);
        var cobrar = await CuentaAsync();
        var restaurar = await MapaAsync(false, banco.Code, cobrar.Code, cobrar.Code, cobrar.Code);
        try
        {
            var cobro = await CobroAsync("tilopay", 5m);
            var (ok, error) = await Svc.PostPaymentAsync(cobro, Admin);
            Assert.False(ok);
            Assert.Contains(banco.Code, error);
            Assert.False(await Svc.IsPostedAsync("payment", cobro.Id!), "con una cuenta inactiva no debe quedar asiento");

            // Sin montos no hay partida doble que registrar (Validate también corre en el posteo automático).
            var sinMonto = await CobroAsync("tilopay", 0m);
            Assert.False((await Svc.PostPaymentAsync(sinMonto, Admin)).Ok);
            Assert.False(await Svc.IsPostedAsync("payment", sinMonto.Id!));

            banco.IsActive = true;
            await Cuentas.UpdateAsync(banco);
            Assert.True((await Svc.PostPaymentAsync(cobro, Admin)).Ok);
            Assert.True(await Svc.IsPostedAsync("payment", cobro.Id!));
            Assert.Equal("El pago ya está contabilizado.", (await Svc.PostPaymentAsync(cobro, Admin)).Error);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task TryPostNoLanzaYDejaLaOperacionIntacta()
    {
        if (Skip) return;
        var cobrar = await CuentaAsync();
        var restaurar = await MapaAsync(true, Unico("NO-EXISTE"), cobrar.Code, cobrar.Code, cobrar.Code);
        try
        {
            var cobro = await CobroAsync("tilopay", 5m);
            await Svc.TryPostPaymentAsync(cobro, "Sistema");
            Assert.False(await Svc.IsPostedAsync("payment", cobro.Id!));
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task CambioDeCodigoTipoOMovimientoConAsientosSeRechaza()
    {
        if (Skip) return;
        var usada = await CuentaAsync();
        var otra = await CuentaAsync();
        var entrada = AsientoEquilibrado(usada.Code, otra.Code);
        Assert.True((await Svc.SaveDraftAsync(entrada, Admin)).Ok);
        Assert.True((await Svc.PostAsync(entrada.Id!, Admin)).Ok);

        var porCodigo = (await Svc.GetAccountAsync(usada.Id))!;
        porCodigo.Code = Unico("N");
        var (okCodigo, errCodigo) = await Svc.SaveAccountAsync(porCodigo, Admin);
        Assert.False(okCodigo);
        Assert.Contains("ya tiene asientos", errCodigo);

        var porTipo = (await Svc.GetAccountAsync(usada.Id))!;
        porTipo.Type = AccountType.Pasivo;
        Assert.False((await Svc.SaveAccountAsync(porTipo, Admin)).Ok, "el tipo no puede cambiar con asientos");

        var porMovimiento = (await Svc.GetAccountAsync(usada.Id))!;
        porMovimiento.IsPostable = false;
        Assert.False((await Svc.SaveAccountAsync(porMovimiento, Admin)).Ok, "la cuenta no puede volverse título con asientos");

        var porNombre = (await Svc.GetAccountAsync(usada.Id))!;
        porNombre.Name = "Nombre nuevo";
        Assert.True((await Svc.SaveAccountAsync(porNombre, Admin)).Ok, "el nombre sí puede cambiar");
        Assert.Equal("Nombre nuevo", (await Svc.GetAccountAsync(usada.Id))!.Name);

        var libre = await CuentaAsync();
        libre.Code = Unico("L");
        Assert.True((await Svc.SaveAccountAsync(libre, Admin)).Ok, "una cuenta sin movimientos sí puede cambiar de código");
    }

    [Fact]
    public async Task DeleteDraftSoloBorraBorradores()
    {
        if (Skip) return;
        var (a, b) = (await CuentaAsync(), await CuentaAsync());
        var registrado = AsientoEquilibrado(a.Code, b.Code);
        Assert.True((await Svc.SaveDraftAsync(registrado, Admin)).Ok);
        Assert.True((await Svc.PostAsync(registrado.Id!, Admin)).Ok);

        var (ok, error) = await Svc.DeleteDraftAsync(registrado.Id!, Admin);
        Assert.False(ok);
        Assert.Contains("se revierte", error);
        Assert.NotNull(await Svc.GetEntryAsync(registrado.Id));

        var borrador = AsientoEquilibrado(a.Code, b.Code);
        Assert.True((await Svc.SaveDraftAsync(borrador, Admin)).Ok);
        Assert.True((await Svc.DeleteDraftAsync(borrador.Id!, Admin)).Ok);
        Assert.Null(await Svc.GetEntryAsync(borrador.Id));
    }

    // ---------- 3. Pendientes de contabilizar ----------

    [Fact]
    public async Task FacturaAceptadaPendienteHastaContabilizarla()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(false, banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var factura = await FacturaAsync("senda");
            var enEspera = await FacturaAsync("senda", status: "submitted");
            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);
            Assert.DoesNotContain(await Svc.PendingPostingsAsync(), p => p.Id == enEspera.Id);

            var (ok, error) = await Svc.PostPendingAsync("invoice", factura.Id!, Admin);
            Assert.True(ok, error);
            Assert.DoesNotContain(await Svc.PendingPostingsAsync(), p => p.Id == factura.Id);

            var asiento = (await Svc.GetEntriesAsync()).First(e => e.SourceId == factura.Id);
            Assert.True(asiento.IsBalanced);
            Assert.Equal(113m, asiento.TotalDebit, 2);
            Assert.Equal("La factura ya está contabilizada.", (await Svc.PostInvoiceAsync(factura, Admin)).Error);
        }
        finally { await restaurar(); }
    }

    [Fact]
    public async Task FacturaDePruebaNoEsPendienteNiSeContabiliza()
    {
        if (Skip) return;
        var prueba = await FacturaAsync("sandbox");
        Assert.DoesNotContain(await Svc.PendingPostingsAsync(), p => p.Id == prueba.Id);
        Assert.Equal("Es un documento de prueba: no se contabiliza.", (await Svc.PostInvoiceAsync(prueba, Admin)).Error);
    }

    [Fact]
    public async Task CobroPendienteHastaContabilizarloYElDePruebaNoCuenta()
    {
        if (Skip) return;
        var (banco, cobrar, ventas, iva) = (await CuentaAsync(), await CuentaAsync(), await CuentaAsync(), await CuentaAsync());
        var restaurar = await MapaAsync(false, banco.Code, cobrar.Code, ventas.Code, iva.Code);
        try
        {
            var cobro = await CobroAsync("tilopay", 5m);
            Assert.Contains(await Svc.PendingPostingsAsync(), p => p.Id == cobro.Id);
            Assert.True((await Svc.PostPendingAsync("payment", cobro.Id!, Admin)).Ok);
            Assert.DoesNotContain(await Svc.PendingPostingsAsync(), p => p.Id == cobro.Id);

            var prueba = await CobroAsync("sandbox", 5m);
            Assert.DoesNotContain(await Svc.PendingPostingsAsync(), p => p.Id == prueba.Id);
            Assert.Equal("Es un documento de prueba: no se contabiliza.", (await Svc.PostPaymentAsync(prueba, Admin)).Error);
        }
        finally { await restaurar(); }
    }
}
