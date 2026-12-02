using System.Text.Json.Nodes;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Network;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Dns;

/// <summary>Crea il provider DNS configurato e verifica la propagazione dei record.</summary>
public class DnsProviderFactory
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DnsProviderFactory> _logger;

    public DnsProviderFactory(IHttpClientFactory httpClientFactory, ILogger<DnsProviderFactory> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Restituisce il provider, oppure null se il DDNS non è configurato.</summary>
    public IDnsProvider? Create(PluginConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(config.DdnsHostname) || string.IsNullOrWhiteSpace(config.DdnsToken))
        {
            return null;
        }

        var http = _httpClientFactory.CreateClient(NetworkDiagnostics.HttpClientName);
        return config.DdnsProvider switch
        {
            DdnsProviders.DuckDns => new DuckDnsProvider(http, config.DdnsToken),
            DdnsProviders.Cloudflare => new CloudflareDnsProvider(http, config.DdnsToken),
            _ => null
        };
    }

    /// <summary>
    /// Attende che il TXT sia visibile da un resolver pubblico (DNS-over-HTTPS di Cloudflare 1.1.1.1).
    /// Restituisce false se non compare entro <paramref name="timeout"/>; in quel caso si prova comunque.
    /// </summary>
    public async Task<bool> WaitForTxtAsync(string name, string expected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var http = _httpClientFactory.CreateClient(NetworkDiagnostics.HttpClientName);
        var deadline = DateTime.UtcNow + timeout;
        var url = $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(name)}&type=TXT";

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd("application/dns-json");
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                var found = json?["Answer"]?.AsArray()
                    .Select(a => a?["data"]?.GetValue<string>()?.Trim('"'))
                    .Any(v => v == expected) ?? false;
                if (found)
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
            {
                _logger.LogDebug(ex, "Controllo propagazione DNS fallito, riprovo");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }
}
