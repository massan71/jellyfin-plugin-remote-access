using System.Collections;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>
/// Minimum checks to pass before exposing the server to the Internet.
/// </summary>
public class SecurityAudit
{
    private readonly IUserManager _userManager;

    public SecurityAudit(IUserManager userManager)
    {
        _userManager = userManager;
    }

    /// <summary>Returns the warnings; an empty list means no blocking issues.</summary>
    public IReadOnlyList<string> Run()
    {
        var warnings = new List<string>();

        foreach (var user in ListUsers())
        {
            if (string.IsNullOrEmpty(user.Password))
            {
                warnings.Add($"User \"{user.Username}\" has no password.");
            }

            if (user.LoginAttemptsBeforeLockout is null or <= 0)
            {
                warnings.Add($"User \"{user.Username}\" is not locked out after failed login attempts.");
            }
        }

        // TODO: also check that HTTPS is enabled before opening the port.
        return warnings;
    }

    /// <summary>
    /// User list compatible with every 10.11.x: early versions expose the <c>Users</c>
    /// property, later ones the <c>GetUsers()</c> method. Calling either one directly
    /// would break the plugin on servers that only have the other.
    /// </summary>
    private IEnumerable<User> ListUsers()
    {
        var type = _userManager.GetType();
        var result = type.GetMethod("GetUsers", Type.EmptyTypes)?.Invoke(_userManager, null)
            ?? type.GetProperty("Users")?.GetValue(_userManager);

        return result is IEnumerable users ? users.OfType<User>() : [];
    }
}
