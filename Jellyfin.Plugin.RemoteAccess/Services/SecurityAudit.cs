using System.Collections;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>Result of the security checks.</summary>
/// <param name="Warnings">Issues to fix before exposing the server.</param>
/// <param name="AdminsWithRemoteAccess">Administrators allowed to sign in from the Internet.</param>
/// <param name="UsersWithoutPassword">Users anyone could sign in as.</param>
public sealed record SecurityReport(
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> AdminsWithRemoteAccess,
    IReadOnlyList<string> UsersWithoutPassword);

/// <summary>
/// Minimum checks to pass before exposing the server to the Internet.
/// </summary>
public class SecurityAudit
{
    private readonly IUserManager _userManager;
    private readonly ILogger<SecurityAudit> _logger;

    public SecurityAudit(IUserManager userManager, ILogger<SecurityAudit> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public SecurityReport Run()
    {
        var warnings = new List<string>();
        var admins = new List<string>();
        var noPassword = new List<string>();

        foreach (var user in ListUsers())
        {
            if (string.IsNullOrEmpty(user.Password))
            {
                warnings.Add($"User \"{user.Username}\" has no password.");
                noPassword.Add(user.Username);
            }

            if (user.LoginAttemptsBeforeLockout is null or <= 0)
            {
                warnings.Add($"User \"{user.Username}\" is not locked out after failed login attempts.");
            }

            if (IsAdminWithRemoteAccess(user))
            {
                admins.Add(user.Username);
                warnings.Add($"Administrator \"{user.Username}\" can sign in from the Internet: "
                    + "a stolen password would give full control of the server.");
            }
        }

        return new SecurityReport(warnings, admins, noPassword);
    }

    /// <summary>
    /// Turns off "Allow remote connections" for every administrator. They keep full access
    /// from the home network. Returns the names of the users changed.
    /// </summary>
    public async Task<IReadOnlyList<string>> RestrictAdminsToHomeNetworkAsync()
    {
        var changed = new List<string>();
        foreach (var user in ListUsers().Where(IsAdminWithRemoteAccess).ToList())
        {
            var policy = _userManager.GetUserDto(user).Policy;
            policy.EnableRemoteAccess = false;
            await _userManager.UpdatePolicyAsync(user.Id, policy).ConfigureAwait(false);
            _logger.LogInformation("Remote access turned off for administrator {User}", user.Username);
            changed.Add(user.Username);
        }

        return changed;
    }

    private static bool IsAdminWithRemoteAccess(User user)
        => user.HasPermission(PermissionKind.IsAdministrator) && user.HasPermission(PermissionKind.EnableRemoteAccess);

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
