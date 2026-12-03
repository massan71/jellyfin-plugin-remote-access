using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.RemoteAccess.Network;
using Jellyfin.Plugin.RemoteAccess.Notifications;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Events.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Logins;

/// <summary>A login from an unknown device, blocked until someone approves it.</summary>
public sealed record PendingApproval(
    string Code,
    Guid UserId,
    string UserName,
    string DeviceId,
    string DeviceName,
    string Client,
    string RemoteIp,
    DateTime CreatedUtc);

/// <summary>
/// Watches successful logins: notifies the ones from outside the home network and, when
/// device approval is on, signs out unknown devices and sends an approval link via ntfy.
/// </summary>
public class LoginGuard
{
    /// <summary>How long an approval link stays valid.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(24);

    /// <summary>Repeated logins of the same device within this window do not send a new notification.</summary>
    private static readonly TimeSpan RenotifyAfter = TimeSpan.FromMinutes(15);

    private const int MaxPending = 100;

    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new();
    private readonly DeviceTrustStore _store;
    private readonly NtfyNotifier _ntfy;
    private readonly ISessionManager _sessionManager;
    private readonly IDeviceManager _deviceManager;
    private readonly IUserManager _userManager;
    private readonly INetworkManager _networkManager;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IServerApplicationHost _appHost;
    private readonly PortMappingService _portMapping;
    private readonly ILogger<LoginGuard> _logger;

    public LoginGuard(
        DeviceTrustStore store,
        NtfyNotifier ntfy,
        ISessionManager sessionManager,
        IDeviceManager deviceManager,
        IUserManager userManager,
        INetworkManager networkManager,
        IServerConfigurationManager serverConfig,
        IServerApplicationHost appHost,
        PortMappingService portMapping,
        ILogger<LoginGuard> logger)
    {
        _store = store;
        _ntfy = ntfy;
        _sessionManager = sessionManager;
        _deviceManager = deviceManager;
        _userManager = userManager;
        _networkManager = networkManager;
        _serverConfig = serverConfig;
        _appHost = appHost;
        _portMapping = portMapping;
        _logger = logger;
    }

    /// <summary>Called by Jellyfin after every successful login.</summary>
    public async Task OnLoginAsync(AuthenticationResultEventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        var session = e.SessionInfo;
        if (config is null || session is null || e.User is null || string.IsNullOrEmpty(session.DeviceId))
        {
            return;
        }

        var userId = e.User.Id;
        var userName = e.User.Name ?? session.UserName ?? "?";
        var deviceName = session.DeviceName ?? "?";
        var client = session.Client ?? "?";
        var ip = session.RemoteEndPoint ?? string.Empty;

        if (IsLocal(ip))
        {
            // Devices used at home are trusted automatically: they will work from outside too.
            if (config.RequireDeviceApproval && _store.Add(new TrustedDevice
            {
                UserId = userId,
                UserName = userName,
                DeviceId = session.DeviceId,
                DeviceName = deviceName,
                Client = client,
                AddedUtc = DateTime.UtcNow,
                Source = "home network"
            }))
            {
                _logger.LogInformation("Device {Device} of {User} trusted (login from the home network)", deviceName, userName);
            }

            return;
        }

        if (config.RequireDeviceApproval && !_store.IsTrusted(userId, session.DeviceId))
        {
            _logger.LogWarning(
                "Login of {User} from unknown device {Device} ({Client}), IP {Ip}: session blocked until approved",
                userName,
                deviceName,
                client,
                ip);
            await RevokeAsync(userId, session.DeviceId).ConfigureAwait(false);

            var pending = AddPending(userId, userName, session.DeviceId, deviceName, client, ip, out var isNew);
            if (isNew)
            {
                _ = Task.Run(() => NotifyPendingAsync(pending));
            }

            return;
        }

        if (config.NotifyRemoteLogins && NtfyNotifier.IsConfigured())
        {
            _ = Task.Run(() => _ntfy.SendAsync(
                $"Remote login: {userName}",
                $"{deviceName} ({client}) from {ip}",
                3,
                ["key"],
                [],
                CancellationToken.None));
        }
    }

    /// <summary>Pending approvals that have not expired yet.</summary>
    public IReadOnlyList<PendingApproval> GetPending()
    {
        Prune();
        return _pending.Values.OrderByDescending(p => p.CreatedUtc).ToList();
    }

    public PendingApproval? FindPending(string? code)
    {
        Prune();
        return !string.IsNullOrEmpty(code) && _pending.TryGetValue(code, out var p) ? p : null;
    }

    /// <summary>Trusts the device of a pending approval. Returns null if the code is invalid or expired.</summary>
    public PendingApproval? Approve(string? code)
    {
        if (FindPending(code) is not { } pending || !_pending.TryRemove(pending.Code, out _))
        {
            return null;
        }

        _store.Add(new TrustedDevice
        {
            UserId = pending.UserId,
            UserName = pending.UserName,
            DeviceId = pending.DeviceId,
            DeviceName = pending.DeviceName,
            Client = pending.Client,
            AddedUtc = DateTime.UtcNow,
            Source = "approved"
        });
        _logger.LogInformation("Device {Device} of {User} approved", pending.DeviceName, pending.UserName);
        return pending;
    }

    /// <summary>Discards a pending approval. Returns null if the code is invalid or expired.</summary>
    public PendingApproval? Deny(string? code)
    {
        if (FindPending(code) is not { } pending || !_pending.TryRemove(pending.Code, out _))
        {
            return null;
        }

        _logger.LogWarning("Device {Device} of {User} denied", pending.DeviceName, pending.UserName);
        return pending;
    }

    /// <summary>Trusts every device that currently has a Jellyfin session. Returns how many were added.</summary>
    public int TrustExistingDevices()
    {
        var devices = _deviceManager.GetDevices(new DeviceQuery()).Items
            .Where(d => !string.IsNullOrEmpty(d.DeviceId))
            .Select(d => new TrustedDevice
            {
                UserId = d.UserId,
                UserName = _userManager.GetUserById(d.UserId)?.Username ?? "?",
                DeviceId = d.DeviceId,
                DeviceName = d.DeviceName ?? "?",
                Client = d.AppName ?? "?",
                AddedUtc = DateTime.UtcNow,
                Source = "existing"
            });
        return _store.AddRange(devices);
    }

    /// <summary>Removes the device from the trusted list and signs it out.</summary>
    public async Task<bool> UntrustAsync(Guid userId, string deviceId)
    {
        var removed = _store.Remove(userId, deviceId);
        await RevokeAsync(userId, deviceId).ConfigureAwait(false);
        return removed;
    }

    /// <summary>True for loopback and for the networks Jellyfin considers local (LAN settings).</summary>
    public bool IsLocal(string? ipText)
    {
        if (!IPAddress.TryParse(ipText, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        return IPAddress.IsLoopback(ip) || _networkManager.IsInLocalNetwork(ip);
    }

    private async Task RevokeAsync(Guid userId, string deviceId)
    {
        // The token is normally saved before the event; if not, try again shortly after.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var tokens = _deviceManager.GetDevices(new DeviceQuery { UserId = userId, DeviceId = deviceId }).Items
                .Select(d => d.AccessToken)
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();
            if (tokens.Count > 0)
            {
                foreach (var token in tokens)
                {
                    await _sessionManager.Logout(token).ConfigureAwait(false);
                }

                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        _logger.LogWarning("No session to sign out for device {DeviceId}", deviceId);
    }

    private PendingApproval AddPending(
        Guid userId, string userName, string deviceId, string deviceName, string client, string ip, out bool isNew)
    {
        Prune();
        var existing = _pending.Values.FirstOrDefault(p => p.UserId == userId && p.DeviceId == deviceId);
        if (existing is not null && DateTime.UtcNow - existing.CreatedUtc < RenotifyAfter)
        {
            isNew = false;
            return existing;
        }

        if (existing is not null)
        {
            _pending.TryRemove(existing.Code, out _);
        }

        // Cap the list so a flood of logins cannot grow it without limits.
        foreach (var old in _pending.Values.OrderBy(p => p.CreatedUtc).Take(Math.Max(0, _pending.Count - MaxPending + 1)))
        {
            _pending.TryRemove(old.Code, out _);
        }

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var pending = new PendingApproval(code, userId, userName, deviceId, deviceName, client, ip, DateTime.UtcNow);
        _pending[code] = pending;
        isNew = true;
        return pending;
    }

    private void Prune()
    {
        var limit = DateTime.UtcNow - PendingLifetime;
        foreach (var p in _pending.Values.Where(p => p.CreatedUtc < limit))
        {
            _pending.TryRemove(p.Code, out _);
        }
    }

    private async Task NotifyPendingAsync(PendingApproval p)
    {
        if (!NtfyNotifier.IsConfigured())
        {
            _logger.LogWarning("Device approval is on but ntfy is not configured: approve {Device} from the dashboard", p.DeviceName);
            return;
        }

        var path = "/RemoteAccessWizard/Approve?code=" + p.Code;
        var actions = new List<NtfyAction>();
        if (PublicBaseUrl() is { } publicUrl)
        {
            actions.Add(new NtfyAction("Review (Internet)", publicUrl + path));
        }

        try
        {
            actions.Add(new NtfyAction("Review (home Wi-Fi)", _appHost.GetApiUrlForLocalAccess(null, false).TrimEnd('/') + path));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Local URL not available");
        }

        await _ntfy.SendAsync(
            $"New device for {p.UserName}: approval needed",
            $"{p.DeviceName} ({p.Client}) signed in from {p.RemoteIp} and was blocked.\n"
                + "Approve it only if it is yours, then sign in again on the device.\n"
                + $"If it was not you, change the password of {p.UserName}.",
            4,
            ["warning", "lock"],
            actions,
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Address of the server from the Internet, based on the DDNS hostname.</summary>
    private string? PublicBaseUrl()
    {
        var config = Plugin.Instance!.Configuration;
        if (string.IsNullOrWhiteSpace(config.DdnsHostname))
        {
            return null;
        }

        var network = _serverConfig.GetNetworkConfiguration();
        var https = network.EnableHttps;
        var port = _portMapping.ActivePublicPort
            ?? (config.PublicPort > 0 ? config.PublicPort : (https ? network.InternalHttpsPort : network.InternalHttpPort));
        var baseUrl = (network.BaseUrl ?? string.Empty).TrimEnd('/');
        return $"{(https ? "https" : "http")}://{config.DdnsHostname.Trim()}:{port}{baseUrl}";
    }
}
