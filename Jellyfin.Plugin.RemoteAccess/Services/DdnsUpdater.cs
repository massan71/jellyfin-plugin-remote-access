using Jellyfin.Plugin.RemoteAccess.Dns;
using Jellyfin.Plugin.RemoteAccess.Network;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>Tiene il nome host DDNS allineato all'IP pubblico.</summary>
public class DdnsUpdater
{
    /// <summary>Anche se l'IP non cambia, ripubblica ogni giorno (DuckDNS e simili lo gradiscono).</summary>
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
    /// Aggiorna il record se l'IP è cambiato (o se <paramref name="force"/>).
    /// Restituisce true se il record è allineato.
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
            config.LastDdnsError = "IP pubblico non disponibile.";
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
            _logger.LogWarning(ex, "Aggiornamento DDNS fallito con {Provider}", provider.Name);
            config.LastDdnsError = ex is DnsProviderException ? ex.Message : "Provider DNS non raggiungibile.";
            return false;
        }
        finally
        {
            plugin.SaveConfiguration();
        }
    }
}
