using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Network;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>
/// Servizio in background: mantiene attivo il metodo di accesso scelto
/// (rinnovo della porta sul router, in futuro tunnel, DDNS e certificati).
/// </summary>
public class RemoteAccessHostedService : BackgroundService
{
    private readonly PortMappingService _portMapping;
    private readonly DdnsUpdater _ddns;
    private readonly AcmeCertificateService _acme;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<RemoteAccessHostedService> _logger;

    public RemoteAccessHostedService(
        PortMappingService portMapping,
        DdnsUpdater ddns,
        AcmeCertificateService acme,
        IServerConfigurationManager serverConfig,
        ILogger<RemoteAccessHostedService> logger)
    {
        _portMapping = portMapping;
        _ddns = ddns;
        _acme = acme;
        _serverConfig = serverConfig;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lascia finire l'avvio del server prima di toccare la rete.
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var config = Plugin.Instance!.Configuration;
            var interval = TimeSpan.FromMinutes(15);
            if (config.Method == AccessMethod.PortMapping)
            {
                interval = TimeSpan.FromMinutes(5); // ricontrolla l'IP pubblico più spesso
            }

            try
            {
                switch (config.Method)
                {
                    case AccessMethod.PortMapping:
                        var renewIn = await KeepPortMappingAsync(config, stoppingToken).ConfigureAwait(false);
                        interval = renewIn < interval ? renewIn : interval;
                        break;

                    case AccessMethod.TailscaleFunnel:
                    case AccessMethod.VpsRelay:
                        // TODO Fase 2: avviare e controllare il processo del tunnel.
                        _logger.LogDebug("Metodo {Method} non ancora implementato", config.Method);
                        break;
                }

                // Il DDNS serve solo quando il server è raggiungibile direttamente (IP pubblico).
                if (config.Method == AccessMethod.PortMapping)
                {
                    await _ddns.UpdateAsync(force: false, stoppingToken).ConfigureAwait(false);
                }

                // Il certificato usa solo il TXT, quindi va bene con qualsiasi metodo.
                await _acme.EnsureCertificateAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Errore nel ciclo di mantenimento dell'accesso remoto");
            }

            await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _portMapping.RemoveMappingAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<TimeSpan> KeepPortMappingAsync(PluginConfiguration config, CancellationToken ct)
    {
        var network = _serverConfig.GetNetworkConfiguration();
        var privatePort = network.EnableHttps ? network.InternalHttpsPort : network.InternalHttpPort;
        var publicPort = config.PublicPort > 0 ? config.PublicPort : privatePort;
        var lifetime = Math.Max(config.MappingLifetimeSeconds, 120);

        await _portMapping.EnsureMappingAsync(privatePort, publicPort, lifetime, ct).ConfigureAwait(false);

        // Rinnova a metà della durata della mappatura.
        return TimeSpan.FromSeconds(lifetime / 2.0);
    }
}
