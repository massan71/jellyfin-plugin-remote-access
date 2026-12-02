using System.Collections;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>
/// Controlli minimi da superare prima di esporre il server su Internet.
/// </summary>
public class SecurityAudit
{
    private readonly IUserManager _userManager;

    public SecurityAudit(IUserManager userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Restituisce gli avvisi; lista vuota = nessun problema bloccante.</summary>
    public IReadOnlyList<string> Run()
    {
        var warnings = new List<string>();

        foreach (var user in ListUsers())
        {
            if (string.IsNullOrEmpty(user.Password))
            {
                warnings.Add($"L'utente \"{user.Username}\" non ha una password.");
            }

            if (user.LoginAttemptsBeforeLockout is null or <= 0)
            {
                warnings.Add($"L'utente \"{user.Username}\" non ha il blocco dopo tentativi di login falliti.");
            }
        }

        // TODO: verificare anche che HTTPS sia attivo prima di aprire la porta.
        return warnings;
    }

    /// <summary>
    /// Elenco utenti compatibile con tutte le 10.11.x: le prime versioni espongono la
    /// proprietà <c>Users</c>, le successive il metodo <c>GetUsers()</c>. Chiamarne uno
    /// direttamente romperebbe il plugin sui server che hanno l'altro.
    /// </summary>
    private IEnumerable<User> ListUsers()
    {
        var type = _userManager.GetType();
        var result = type.GetMethod("GetUsers", Type.EmptyTypes)?.Invoke(_userManager, null)
            ?? type.GetProperty("Users")?.GetValue(_userManager);

        return result is IEnumerable users ? users.OfType<User>() : [];
    }
}
