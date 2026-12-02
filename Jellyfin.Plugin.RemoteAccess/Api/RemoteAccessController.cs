using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using MediaBrowser.Controller;
using Jellyfin.Plugin.RemoteAccess.Network;
using Jellyfin.Plugin.RemoteAccess.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.RemoteAccess.Api;

/// <summary>Richiesta di applicazione del metodo scelto nel wizard.</summary>
public sealed record ApplyRequest([Required] AccessMethod Method, int PublicPort);

/// <summary>Stato corrente mostrato nella dashboard.</summary>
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

/// <summary>Esito di un'operazione avviata a mano dalla dashboard.</summary>
public sealed record ActionResponse(bool Success, string Message);

/// <summary>API usate dalla pagina del wizard. Solo amministratori.</summary>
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

    /// <summary>Aggiorna subito il record DNS con l'IP pubblico attuale.</summary>
    [HttpPost("Ddns/Update")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ActionResponse>> UpdateDdns(CancellationToken cancellationToken)
    {
        var ok = await _ddns.UpdateAsync(force: true, cancellationToken).ConfigureAwait(false);
        var config = Plugin.Instance!.Configuration;
        return new ActionResponse(
            ok,
            ok ? $"{config.DdnsHostname} → {config.LastPublishedIp}" : NonEmpty(config.LastDdnsError, "DDNS non configurato."));
    }

    /// <summary>
    /// Richiede subito un certificato Let's Encrypt. Può durare qualche minuto
    /// (attesa della propagazione DNS).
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
                ? $"Certificato ottenuto, valido fino al {config.CertificateExpiresUtc:d}. Riavvia Jellyfin per attivare HTTPS."
                : NonEmpty(config.LastAcmeError, "Emissione già in corso, riprova tra qualche minuto."));
    }

    private static string NonEmpty(string value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

    /// <summary>Analizza la rete e suggerisce il metodo di accesso.</summary>
    [HttpGet("Diagnostics")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<DiagnosticsResult>> GetDiagnostics(CancellationToken cancellationToken)
        => await _diagnostics.RunAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Avvisi di sicurezza da risolvere prima di esporre il server.</summary>
    [HttpGet("Security")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<string>> GetSecurity() => Ok(_securityAudit.Run());

    /// <summary>Stato attuale dell'accesso remoto.</summary>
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
    /// Salva il metodo scelto e adegua la configurazione di rete di Jellyfin.
    /// Il servizio in background applica la porta entro pochi secondi.
    /// </summary>
    [HttpPost("Apply")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Apply([FromBody] ApplyRequest request, CancellationToken cancellationToken)
    {
        if (request.Method is AccessMethod.TailscaleFunnel or AccessMethod.VpsRelay)
        {
            return Conflict("Metodo non ancora implementato (Fase 2).");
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

        // TODO Fase 2: aggiungere l'IP del tunnel ai KnownProxies.
        return NoContent();
    }
}
