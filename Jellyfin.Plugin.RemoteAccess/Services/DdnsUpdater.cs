using Jellyfin.Plugin.RemoteAccess.Dns;
using Jellyfin.Plugin.RemoteAccess.Network;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>Keeps the DDNS hostname in sync with the public IP.</summary>
public class DdnsUpdater
{
    /// <summary>Republish once a day even if the IP has not changed (DuckDNS and similar services like it).</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);

    private readonly DnsProviderFactory _providers;
    private readonly NetworkDiagnostics _diagnostics;
    private readonly ILogger<DdnsUpdater> _logger;

    public DdnsUpdater(DnsProviderFactory providers, NetworkDiagnostics diagnostics, ILogger<DdnsUpdater> logger)
    {
        _providers = providers;
        _diagnostics = diagnostics;
        _logger = logger;
    }

    /// <summary>
    /// Updates the record if the IP changed (or if <paramref name="force"/>).
    /// Returns true if the record is in sync.
    /// </summary>
    public async Task<bool> UpdateAsync(bool force, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var config = plugin.Configuration;
        var provider = _providers.Create(config);
        if (provider is null)
        {
            return false;
        }

        var ip = await _diagnostics.GetPublicIpAsync(cancellationToken).ConfigureAwait(false);
        if (ip is null)
        {
            config.LastDdnsError = "Public IP not available.";
            plugin.SaveConfiguration();
            return false;
        }

        var unchanged = ip.ToString() == config.LastPublishedIp
            && config.LastDdnsUpdateUtc is { } last
            && DateTime.UtcNow - last < RefreshInterval;
        if (unchanged && !force && string.IsNullOrEmpty(config.LastDdnsError))
        {
            return true;
        }

        try
        {
            await provider.UpdateAddressAsync(config.DdnsHostname, ip, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Provider}: {Host} → {Ip}", provider.Name, config.DdnsHostname, ip);
            config.LastPublishedIp = ip.ToString();
            config.LastDdnsUpdateUtc = DateTime.UtcNow;
            config.LastDdnsError = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is DnsProviderException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "DDNS update with {Provider} failed", provider.Name);
            config.LastDdnsError = ex is DnsProviderException ? ex.Message : "DNS provider unreachable.";
            return false;
        }
        finally
        {
            plugin.SaveConfiguration();
        }
    }
}
