using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Network;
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

    public RemoteAccessController(
        NetworkDiagnostics diagnostics,
        SecurityAudit securityAudit,
        PortMappingService portMapping,
        IServerConfigurationManager serverConfig,
        DdnsUpdater ddns,
        AcmeCertificateService acme,
        IServerApplicationHost appHost)
    {
        _diagnostics = diagnostics;
        _securityAudit = securityAudit;
        _portMapping = portMapping;
        _serverConfig = serverConfig;
        _ddns = ddns;
        _acme = acme;
        _appHost = appHost;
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
    public ActionResult<IReadOnlyList<string>> GetSecurity() => Ok(_securityAudit.Run());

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
