using Dana.Models;

namespace Dana.Services.Accounting;

/// <summary>Quién hace un cambio contable. <c>CanWrite</c> lo decide <see cref="AccountingAccess"/> o la sesión del administrador.</summary>
public record AccountingActor(string Name, bool CanWrite, bool IsAutomatic = false)
{
    /// <summary>Posteo automático (facturas y pagos): lo hace el sistema, no una persona.</summary>
    public static AccountingActor System(string? name = null) => new(string.IsNullOrWhiteSpace(name) ? "Sistema" : name, true, true);
}

/// <summary>Permiso para modificar la contabilidad, decidido en el servicio y no solo en la pantalla.
/// Los nombres de usuario no son únicos: un nombre solo concede permiso si todos los usuarios activos con ese nombre son administradores.</summary>
public class AccountingAccess
{
    public const string Denied = "Solo un administrador puede modificar la contabilidad.";

    private readonly UserService _users;

    public AccountingAccess(UserService users)
    {
        _users = users;
    }

    public async Task<AccountingActor> ForUserAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new("Sistema", false);

        var homonyms = (await _users.GetAllAsync()).Where(u => u.IsActive && u.Name == name).ToList();
        var canWrite = homonyms.Count > 0 && homonyms.All(u => u.Role == Roles.Admin);
        return new(name, canWrite);
    }
}
