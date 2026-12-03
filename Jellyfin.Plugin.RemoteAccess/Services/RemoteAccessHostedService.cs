using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Network;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>
/// Background service: keeps the chosen access method running
/// (router port renewal, DDNS and certificates; tunnels in the future).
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
        // Let the server finish starting before touching the network.
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var config = Plugin.Instance!.Configuration;
            var interval = TimeSpan.FromMinutes(15);
            if (config.Method == AccessMethod.PortMapping)
            {
                interval = TimeSpan.FromMinutes(5); // check the public IP more often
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
                        // TODO Phase 2: start and monitor the tunnel process.
                        _logger.LogDebug("Method {Method} not implemented yet", config.Method);
                        break;
                }

                // DDNS is only needed when the server is reached directly (public IP).
                if (config.Method == AccessMethod.PortMapping)
                {
                    await _ddns.UpdateAsync(force: false, stoppingToken).ConfigureAwait(false);
                }

                // The certificate only uses a TXT record, so it works with any method.
                await _acme.EnsureCertificateAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error in the remote access maintenance loop");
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

        // Renew halfway through the mapping lifetime.
        return TimeSpan.FromSeconds(lifetime / 2.0);
    }
}
