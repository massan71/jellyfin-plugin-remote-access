using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Logins;
using Jellyfin.Plugin.RemoteAccess.Network;
using Jellyfin.Plugin.RemoteAccess.Notifications;
using Jellyfin.Plugin.RemoteAccess.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.RemoteAccess.Api;

/// <summary>Request to apply the method chosen in the wizard.</summary>
public sealed record ApplyRequest([Required] AccessMethod Method, int PublicPort);

/// <summary>Current status shown in the dashboard.</summary>
public sealed record StatusResponse(
    AccessMethod Method,
    int? MappedPublicPort,
    bool RemoteAccessEnabled,
    bool HttpsEnabled,
    string Hostname,
    string LastPublishedIp,
    DateTime? LastDdnsUpdateUtc,
    string LastDdnsError,
    DateTime? CertificateExpiresUtc,
    string LastAcmeError,
    string? AcmeBlockedReason,
    bool RestartPending);

/// <summary>Result of an action started manually from the dashboard.</summary>
public sealed record ActionResponse(bool Success, string Message);

/// <summary>Trusted devices and logins waiting for approval.</summary>
public sealed record DevicesResponse(IReadOnlyList<TrustedDevice> Trusted, IReadOnlyList<PendingApproval> Pending);

/// <summary>Identifies a trusted device.</summary>
public sealed record DeviceKey([Required] Guid UserId, [Required] string DeviceId);

/// <summary>API used by the wizard page. Administrators only.</summary>
[ApiController]
[Route("RemoteAccessWizard")]
[Authorize(Policy = "RequiresElevation")]
[Produces("application/json")]
public class RemoteAccessController : ControllerBase
{
    private readonly NetworkDiagnostics _diagnostics;
    private readonly SecurityAudit _securityAudit;
    private readonly PortMappingService _portMapping;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly DdnsUpdater _ddns;
    private readonly AcmeCertificateService _acme;
    private readonly IServerApplicationHost _appHost;
    private readonly LoginGuard _loginGuard;
    private readonly DeviceTrustStore _trustStore;
    private readonly NtfyNotifier _ntfy;

    public RemoteAccessController(
        NetworkDiagnostics diagnostics,
        SecurityAudit securityAudit,
        PortMappingService portMapping,
        IServerConfigurationManager serverConfig,
        DdnsUpdater ddns,
        AcmeCertificateService acme,
        IServerApplicationHost appHost,
        LoginGuard loginGuard,
        DeviceTrustStore trustStore,
        NtfyNotifier ntfy)
    {
        _diagnostics = diagnostics;
        _securityAudit = securityAudit;
        _portMapping = portMapping;
        _serverConfig = serverConfig;
        _ddns = ddns;
        _acme = acme;
        _appHost = appHost;
        _loginGuard = loginGuard;
        _trustStore = trustStore;
        _ntfy = ntfy;
    }

    /// <summary>Updates the DNS record with the current public IP right away.</summary>
    [HttpPost("Ddns/Update")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> UpdateDdns(CancellationToken cancellationToken)
    {
        var ok = await _ddns.UpdateAsync(force: true, cancellationToken).ConfigureAwait(false);
        var config = Plugin.Instance!.Configuration;
        return new ActionResponse(
            ok,
            ok ? $"{config.DdnsHostname} → {config.LastPublishedIp}" : NonEmpty(config.LastDdnsError, "DDNS is not configured."));
    }

    /// <summary>
    /// Requests a Let's Encrypt certificate right away. It can take a few minutes
    /// (waiting for DNS propagation).
    /// </summary>
    [HttpPost("Certificate/Issue")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> IssueCertificate(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        if (AcmeCertificateService.MissingPrerequisite(config) is { } missing)
        {
            return new ActionResponse(false, missing);
        }

        var issued = await _acme.EnsureCertificateAsync(force: true, cancellationToken).ConfigureAwait(false);
        return new ActionResponse(
            issued,
            issued
                ? $"Certificate issued, valid until {config.CertificateExpiresUtc:d}. Restart Jellyfin to enable HTTPS."
                : NonEmpty(config.LastAcmeError, "Issuance already in progress, try again in a few minutes."));
    }

    private static string NonEmpty(string value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

    /// <summary>Analyzes the network and suggests an access method.</summary>
    [HttpGet("Diagnostics")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<DiagnosticsResult>> GetDiagnostics(CancellationToken cancellationToken)
        => await _diagnostics.RunAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Security warnings to fix before exposing the server.</summary>
    [HttpGet("Security")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<SecurityReport> GetSecurity() => _securityAudit.Run();

    /// <summary>
    /// Turns off remote access for administrators. Refused when called from outside the home
    /// network, because the caller would lock themselves out.
    /// </summary>
    [HttpPost("Security/RestrictAdmins")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> RestrictAdmins()
    {
        if (!_loginGuard.IsLocal(HttpContext.Connection.RemoteIpAddress?.ToString()))
        {
            return new ActionResponse(false, "Do this from the home network: from outside you would lock yourself out.");
        }

        var changed = await _securityAudit.RestrictAdminsToHomeNetworkAsync().ConfigureAwait(false);
        return new ActionResponse(
            true,
            changed.Count == 0
                ? "No administrator had remote access."
                : "Remote access turned off for: " + string.Join(", ", changed) + ".");
    }

    /// <summary>Sends a test notification with the saved ntfy settings.</summary>
    [HttpPost("Notifications/Test")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> TestNotification(CancellationToken cancellationToken)
    {
        var error = await _ntfy.SendAsync(
            "Jellyfin: test notification",
            "Notifications from Remote Access Wizard work.",
            3,
            ["white_check_mark"],
            [],
            cancellationToken).ConfigureAwait(false);
        return new ActionResponse(error is null, error ?? "Notification sent: check the ntfy app.");
    }

    /// <summary>Trusted devices and pending approvals.</summary>
    [HttpGet("Devices")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<DevicesResponse> GetDevices() => new DevicesResponse(_trustStore.GetAll(), _loginGuard.GetPending());

    /// <summary>Trusts every device that is currently signed in.</summary>
    [HttpPost("Devices/TrustExisting")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ActionResponse> TrustExisting()
    {
        var added = _loginGuard.TrustExistingDevices();
        return new ActionResponse(true, $"{added} device(s) added to the trusted list.");
    }

    /// <summary>Approves a pending login from the dashboard.</summary>
    [HttpPost("Devices/Approve/{code}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ActionResponse> ApproveDevice([FromRoute] string code)
    {
        var approved = _loginGuard.Approve(code);
        return new ActionResponse(
            approved is not null,
            approved is null ? "Request expired." : $"{approved.DeviceName} approved: sign in again on the device.");
    }

    /// <summary>Removes a trusted device and signs it out.</summary>
    [HttpPost("Devices/Remove")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> RemoveDevice([FromBody] DeviceKey key)
    {
        var removed = await _loginGuard.UntrustAsync(key.UserId, key.DeviceId).ConfigureAwait(false);
        return new ActionResponse(removed, removed ? "Device removed and signed out." : "Device not found.");
    }

    /// <summary>Current remote access status.</summary>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatusResponse> GetStatus()
    {
        var network = _serverConfig.GetNetworkConfiguration();
        var config = Plugin.Instance!.Configuration;
        return new StatusResponse(
            config.Method,
            _portMapping.ActivePublicPort,
            network.EnableRemoteAccess,
            network.EnableHttps,
            config.DdnsHostname,
            config.LastPublishedIp,
            config.LastDdnsUpdateUtc,
            config.LastDdnsError,
            config.CertificateExpiresUtc,
            config.LastAcmeError,
            AcmeCertificateService.MissingPrerequisite(config),
            _appHost.HasPendingRestart);
    }

    /// <summary>
    /// Saves the chosen method and updates Jellyfin's network configuration.
    /// The background service applies the port within a few seconds.
    /// </summary>
    [HttpPost("Apply")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Apply([FromBody] ApplyRequest request, CancellationToken cancellationToken)
    {
        if (request.Method is AccessMethod.TailscaleFunnel or AccessMethod.VpsRelay)
        {
            return Conflict("Method not implemented yet (Phase 2).");
        }

        var plugin = Plugin.Instance!;
        plugin.Configuration.Method = request.Method;
        plugin.Configuration.PublicPort = request.PublicPort;
        plugin.SaveConfiguration();

        var network = _serverConfig.GetNetworkConfiguration();
        network.EnableRemoteAccess = request.Method != AccessMethod.None;
        _serverConfig.SaveConfiguration("network", network);

        if (request.Method == AccessMethod.None)
        {
            await _portMapping.RemoveMappingAsync().ConfigureAwait(false);
        }

        // TODO Phase 2: add the tunnel IP to KnownProxies.
        return NoContent();
    }
}
