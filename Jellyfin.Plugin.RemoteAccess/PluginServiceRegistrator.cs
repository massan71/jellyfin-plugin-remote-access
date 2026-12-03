using Jellyfin.Plugin.RemoteAccess.Certificates;
using Jellyfin.Plugin.RemoteAccess.Dns;
using Jellyfin.Plugin.RemoteAccess.Logins;
using Jellyfin.Plugin.RemoteAccess.Network;
using Jellyfin.Plugin.RemoteAccess.Notifications;
using Jellyfin.Plugin.RemoteAccess.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Authentication;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAccess;

/// <summary>Registers the plugin services in Jellyfin's DI container.</summary>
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
        serviceCollection.AddSingleton<ServerSettings>();
        serviceCollection.AddSingleton<ReachabilityChecker>();
        serviceCollection.AddSingleton<NtfyNotifier>();
        serviceCollection.AddSingleton<DeviceTrustStore>();
        serviceCollection.AddSingleton<LoginGuard>();
        serviceCollection.AddScoped<IEventConsumer<AuthenticationResultEventArgs>, LoginEventConsumer>();
        serviceCollection.AddHostedService<RemoteAccessHostedService>();
    }
}
