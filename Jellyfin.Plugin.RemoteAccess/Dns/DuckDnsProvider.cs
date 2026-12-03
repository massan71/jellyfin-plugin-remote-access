using System.Net;

namespace Jellyfin.Plugin.RemoteAccess.Dns;

/// <summary>
/// DuckDNS (free). The token is the one shown on duckdns.org after logging in.
/// DuckDNS handles a single TXT record per domain, which also works for <c>_acme-challenge</c>.
/// </summary>
public class DuckDnsProvider : IDnsProvider
{
    private const string Suffix = ".duckdns.org";

    private readonly HttpClient _http;
    private readonly string _token;

    public DuckDnsProvider(HttpClient http, string token)
    {
        _http = http;
        _token = token;
    }

    public string Name => "DuckDNS";

    public async Task UpdateAddressAsync(string hostname, IPAddress address, CancellationToken cancellationToken)
        => await CallAsync($"domains={Domain(hostname)}&ip={address}", cancellationToken).ConfigureAwait(false);

    public async Task<string?> SetAcmeTxtAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        await CallAsync($"domains={Domain(hostname)}&txt={Uri.EscapeDataString(value)}", cancellationToken).ConfigureAwait(false);
        return null;
    }

    public async Task ClearAcmeTxtAsync(string hostname, string? handle, CancellationToken cancellationToken)
        => await CallAsync($"domains={Domain(hostname)}&txt=removed&clear=true", cancellationToken).ConfigureAwait(false);

    /// <summary>"myjellyfin.duckdns.org" → "myjellyfin".</summary>
    internal static string Domain(string hostname)
    {
        var host = hostname.Trim().TrimEnd('.').ToLowerInvariant();
        if (!host.EndsWith(Suffix, StringComparison.Ordinal))
        {
            throw new DnsProviderException($"With DuckDNS the hostname must end with {Suffix}.");
        }

        var sub = host[..^Suffix.Length];
        // For "a.b.duckdns.org" DuckDNS only wants the last label before the suffix.
        var lastDot = sub.LastIndexOf('.');
        return lastDot >= 0 ? sub[(lastDot + 1)..] : sub;
    }

    private async Task CallAsync(string query, CancellationToken cancellationToken)
    {
        var url = $"https://www.duckdns.org/update?{query}&token={Uri.EscapeDataString(_token)}";
        var body = (await _http.GetStringAsync(url, cancellationToken).ConfigureAwait(false)).Trim();
        if (!body.StartsWith("OK", StringComparison.Ordinal))
        {
            throw new DnsProviderException("DuckDNS rejected the request: check the hostname and token.");
        }
    }
}
