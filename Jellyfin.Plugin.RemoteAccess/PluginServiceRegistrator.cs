using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Dns;
using Jellyfin.Plugin.RemoteAccess.Network;
using Jellyfin.Plugin.RemoteAccess.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAccess;

/// <summary>Registra i servizi del plugin nel container DI di Jellyfin.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient(NetworkDiagnostics.HttpClientName);
        serviceCollection.AddSingleton<NetworkDiagnostics>();
        serviceCollection.AddSingleton<PortMappingService>();
        serviceCollection.AddSingleton<SecurityAudit>();
        serviceCollection.AddSingleton<DnsProviderFactory>();
        serviceCollection.AddSingleton<DdnsUpdater>();
        serviceCollection.AddSingleton<AcmeCertificateService>();
        serviceCollection.AddHostedService<RemoteAccessHostedService>();
    }
}
