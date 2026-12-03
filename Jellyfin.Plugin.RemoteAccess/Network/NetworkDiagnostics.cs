using System.Net;
using System.Net.Sockets;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Network;

/// <summary>Result of the network diagnostics, shown on the wizard page.</summary>
public sealed record DiagnosticsResult(
    string? PublicIp,
    string? RouterExternalIp,
    bool UpnpAvailable,
    bool IsCgnat,
    bool RunningInDocker,
    AccessMethod Recommended,
    IReadOnlyList<string> Notes);

/// <summary>
/// Works out what kind of network the user has and which access method fits it.
/// </summary>
public class NetworkDiagnostics
{
    public const string HttpClientName = "RemoteAccessWizard";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PortMappingService _portMapping;
    private readonly ILogger<NetworkDiagnostics> _logger;

    public NetworkDiagnostics(
        IHttpClientFactory httpClientFactory,
        PortMappingService portMapping,
        ILogger<NetworkDiagnostics> logger)
    {
        _httpClientFactory = httpClientFactory;
        _portMapping = portMapping;
        _logger = logger;
    }

    public async Task<DiagnosticsResult> RunAsync(CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        var config = Plugin.Instance!.Configuration;

        var publicIp = await GetPublicIpAsync(config.PublicIpEndpoint, cancellationToken).ConfigureAwait(false);
        if (publicIp is null)
        {
            notes.Add("Could not determine the public IP (no connection or service unreachable).");
        }

        var device = await _portMapping.DiscoverAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        IPAddress? routerIp = null;
        if (device is not null)
        {
            try
            {
                routerIp = await device.GetExternalIPAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The router answers UPnP/NAT-PMP but does not return its external IP");
            }
        }
        else
        {
            notes.Add("No UPnP/NAT-PMP router found: enable it on the router or use a tunnel.");
        }

        var isCgnat = IsCgnat(routerIp, publicIp);
        if (isCgnat)
        {
            notes.Add("CGNAT or double NAT detected: port forwarding is not enough, a tunnel is needed (Tailscale or VPS).");
        }

        var inDocker = File.Exists("/.dockerenv");
        if (inDocker)
        {
            notes.Add("Jellyfin runs in Docker: UPnP only works with network_mode: host.");
        }

        AccessMethod recommended;
        if (device is not null && !isCgnat && publicIp is not null)
        {
            recommended = AccessMethod.PortMapping;
        }
        else if (isCgnat || device is null)
        {
            recommended = AccessMethod.TailscaleFunnel;
        }
        else
        {
            recommended = AccessMethod.None;
        }

        return new DiagnosticsResult(
            publicIp?.ToString(),
            routerIp?.ToString(),
            device is not null,
            isCgnat,
            inDocker,
            recommended,
            notes);
    }

    /// <summary>Public IPv4 address as seen from the Internet, or null.</summary>
    public Task<IPAddress?> GetPublicIpAsync(CancellationToken cancellationToken)
        => GetPublicIpAsync(Plugin.Instance!.Configuration.PublicIpEndpoint, cancellationToken);

    private async Task<IPAddress?> GetPublicIpAsync(string endpoint, CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(5);
            var text = await client.GetStringAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return IPAddress.TryParse(text.Trim(), out var ip) ? ip : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Reading the public IP from {Endpoint} failed", endpoint);
            return null;
        }
    }

    /// <summary>
    /// CGNAT / double NAT: the router's WAN IP is private or in the 100.64.0.0/10 range,
    /// or does not match the IP seen from the Internet.
    /// </summary>
    internal static bool IsCgnat(IPAddress? routerExternalIp, IPAddress? publicIp)
    {
        if (routerExternalIp is null || routerExternalIp.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = routerExternalIp.GetAddressBytes();
        var isSharedRange = b[0] == 100 && b[1] >= 64 && b[1] <= 127; // 100.64.0.0/10 (RFC 6598)
        var isPrivate = b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);

        return isSharedRange || isPrivate || (publicIp is not null && !publicIp.Equals(routerExternalIp));
    }
}
