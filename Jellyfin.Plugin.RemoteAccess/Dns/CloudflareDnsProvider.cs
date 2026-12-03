using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.RemoteAccess.Dns;

/// <summary>
/// Cloudflare DNS (DNS only, not the proxy or Tunnel).
/// Needs an API token with the "Zone → DNS → Edit" permission on the zone.
/// The A record is always set with <c>proxied: false</c>: streaming through the Cloudflare
/// proxy violates their terms on the Free/Pro/Business plans.
/// </summary>
public class CloudflareDnsProvider : IDnsProvider
{
    private const string ApiBase = "https://api.cloudflare.com/client/v4/";

    private readonly HttpClient _http;
    private readonly string _token;
    private string? _zoneId;

    public CloudflareDnsProvider(HttpClient http, string token)
    {
        _http = http;
        _token = token;
    }

    public string Name => "Cloudflare DNS";

    public async Task UpdateAddressAsync(string hostname, IPAddress address, CancellationToken cancellationToken)
    {
        var zone = await GetZoneIdAsync(hostname, cancellationToken).ConfigureAwait(false);
        var host = Normalize(hostname);
        var existing = await SendAsync(
            HttpMethod.Get,
            $"zones/{zone}/dns_records?type=A&name={Uri.EscapeDataString(host)}",
            null,
            cancellationToken).ConfigureAwait(false);

        var record = new { type = "A", name = host, content = address.ToString(), ttl = 300, proxied = false };
        var recordId = existing?["result"]?.AsArray().FirstOrDefault()?["id"]?.GetValue<string>();

        if (recordId is null)
        {
            await SendAsync(HttpMethod.Post, $"zones/{zone}/dns_records", record, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SendAsync(HttpMethod.Put, $"zones/{zone}/dns_records/{recordId}", record, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> SetAcmeTxtAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        var zone = await GetZoneIdAsync(hostname, cancellationToken).ConfigureAwait(false);
        var record = new { type = "TXT", name = "_acme-challenge." + Normalize(hostname), content = value, ttl = 60 };
        var created = await SendAsync(HttpMethod.Post, $"zones/{zone}/dns_records", record, cancellationToken).ConfigureAwait(false);
        return created?["result"]?["id"]?.GetValue<string>();
    }

    public async Task ClearAcmeTxtAsync(string hostname, string? handle, CancellationToken cancellationToken)
    {
        if (handle is null)
        {
            return;
        }

        var zone = await GetZoneIdAsync(hostname, cancellationToken).ConfigureAwait(false);
        await SendAsync(HttpMethod.Delete, $"zones/{zone}/dns_records/{handle}", null, cancellationToken).ConfigureAwait(false);
    }

    private static string Normalize(string hostname) => hostname.Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>Finds the zone by walking up the name: jf.home.example.com → home.example.com → example.com.</summary>
    private async Task<string> GetZoneIdAsync(string hostname, CancellationToken cancellationToken)
    {
        if (_zoneId is not null)
        {
            return _zoneId;
        }

        var labels = Normalize(hostname).Split('.');
        for (var i = 0; i < labels.Length - 1; i++)
        {
            var candidate = string.Join('.', labels[i..]);
            var response = await SendAsync(HttpMethod.Get, $"zones?name={Uri.EscapeDataString(candidate)}", null, cancellationToken).ConfigureAwait(false);
            var id = response?["result"]?.AsArray().FirstOrDefault()?["id"]?.GetValue<string>();
            if (id is not null)
            {
                return _zoneId = id;
            }
        }

        throw new DnsProviderException($"No Cloudflare zone found for {hostname}: does the token have access to the domain?");
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, ApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);

        if (!response.IsSuccessStatusCode || json?["success"]?.GetValue<bool>() == false)
        {
            var message = json?["errors"]?.AsArray().FirstOrDefault()?["message"]?.GetValue<string>()
                ?? response.ReasonPhrase
                ?? "unknown error";
            throw new DnsProviderException($"Cloudflare: {message}");
        }

        return json;
    }
}
