using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.RemoteAccess.Notifications;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Network;

/// <summary>Outcome of a reachability test.</summary>
/// <param name="Reachable">Jellyfin answered from at least one location on the Internet.</param>
/// <param name="Summary">One-line result.</param>
/// <param name="Details">One line per test location, plus the certificate check.</param>
public sealed record ReachabilityResult(bool Reachable, string Summary, IReadOnlyList<string> Details);

/// <summary>
/// Checks that Jellyfin answers from the Internet. Most home routers have no NAT loopback, so the
/// server cannot test its own public address: the request is made by check-host.net nodes in
/// other countries. The certificate is also checked locally, against the public hostname.
/// </summary>
public class ReachabilityChecker
{
    private const string CheckHost = "https://check-host.net";
    private const int Nodes = 3;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(40);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly NtfyNotifier _ntfy;
    private readonly ILogger<ReachabilityChecker> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public ReachabilityChecker(
        IHttpClientFactory httpClientFactory,
        IServerConfigurationManager serverConfig,
        NtfyNotifier ntfy,
        ILogger<ReachabilityChecker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _serverConfig = serverConfig;
        _ntfy = ntfy;
        _logger = logger;
    }

    /// <summary>
    /// Runs the test, saves the result and, if <paramref name="notifyOnChange"/>, sends an ntfy
    /// notification when the server stops (or starts again) answering.
    /// </summary>
    public async Task<ReachabilityResult> RunAndRecordAsync(bool notifyOnChange, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await CheckAsync(cancellationToken).ConfigureAwait(false);
            var plugin = Plugin.Instance!;
            var previous = plugin.Configuration.LastReachabilityOk;
            plugin.Configuration.LastReachabilityCheckUtc = DateTime.UtcNow;
            plugin.Configuration.LastReachabilityOk = result.Reachable;
            plugin.Configuration.LastReachabilityDetail = result.Summary;
            plugin.SaveConfiguration();

            if (notifyOnChange && previous != result.Reachable && (previous is not null || !result.Reachable))
            {
                await _ntfy.SendAsync(
                    result.Reachable ? "Jellyfin is reachable again" : "Jellyfin is not reachable from the Internet",
                    result.Summary + "\n" + string.Join("\n", result.Details),
                    result.Reachable ? 3 : 4,
                    [result.Reachable ? "white_check_mark" : "rotating_light"],
                    [],
                    cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<ReachabilityResult> CheckAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var network = _serverConfig.GetNetworkConfiguration();
        var baseUrl = PublicUrl.Build(config, network);
        if (baseUrl is null)
        {
            return new ReachabilityResult(false, "No public hostname configured (step 4).", []);
        }

        var target = baseUrl + "/System/Info/Public";
        var details = new List<string>();
        var ok = 0;
        var total = 0;

        try
        {
            foreach (var (location, line, success) in await CheckFromInternetAsync(target, cancellationToken).ConfigureAwait(false))
            {
                total++;
                ok += success ? 1 : 0;
                details.Add($"{(success ? "✅" : "❌")} {location}: {line}");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "check-host.net test failed");
            details.Add("⚠️ check-host.net not available: " + ex.Message);
        }

        if (network.EnableHttps && !string.IsNullOrWhiteSpace(config.DdnsHostname))
        {
            details.Add(await CheckCertificateLocallyAsync(config.DdnsHostname.Trim(), network.InternalHttpsPort, cancellationToken)
                .ConfigureAwait(false));
        }

        var summary = total == 0
            ? $"Test from the Internet not available for {baseUrl}."
            : ok > 0
                ? $"{baseUrl} answers from {ok} of {total} locations."
                : $"{baseUrl} does not answer from the Internet ({total} locations tried).";
        return new ReachabilityResult(ok > 0, summary, details);
    }

    /// <summary>Asks check-host.net nodes to open the URL; returns one entry per node.</summary>
    private async Task<List<(string Location, string Line, bool Success)>> CheckFromInternetAsync(
        string target, CancellationToken cancellationToken)
    {
        var http = _httpClientFactory.CreateClient(NetworkDiagnostics.HttpClientName);
        var start = await GetJsonAsync(
            http,
            $"{CheckHost}/check-http?host={Uri.EscapeDataString(target)}&max_nodes={Nodes}",
            cancellationToken).ConfigureAwait(false);

        var requestId = start?["request_id"]?.GetValue<string>()
            ?? throw new InvalidOperationException("unexpected answer");
        var nodes = start["nodes"]?.AsObject().ToDictionary(
            n => n.Key,
            n => string.Join(", ", new[] { n.Value?[1]?.GetValue<string>(), n.Value?[2]?.GetValue<string>() }
                .Where(s => !string.IsNullOrEmpty(s))))
            ?? [];

        var deadline = DateTime.UtcNow + MaxWait;
        JsonObject? results = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            results = (await GetJsonAsync(http, $"{CheckHost}/check-result/{Uri.EscapeDataString(requestId)}", cancellationToken)
                .ConfigureAwait(false))?.AsObject();
            if (results is not null && nodes.Keys.All(k => results[k] is not null))
            {
                break;
            }
        }

        var list = new List<(string, string, bool)>();
        foreach (var (node, location) in nodes)
        {
            var name = string.IsNullOrEmpty(location) ? node : location;

            // Format: [[1, 0.13, "OK", "200", "1.2.3.4"]] or [[0, 10.0, "Connection timed out", null, null]].
            if (results?[node] is not JsonArray outer || outer.Count == 0 || outer[0] is not JsonArray r)
            {
                list.Add((name, "no answer from the test node", false));
                continue;
            }

            var success = r[0]?.GetValueKind() == JsonValueKind.Number && r[0]!.GetValue<int>() == 1;
            var message = r.Count > 2 ? r[2]?.ToString() : null;
            var status = r.Count > 3 ? r[3]?.ToString() : null;
            var seconds = r.Count > 1 && r[1]?.GetValueKind() == JsonValueKind.Number ? r[1]!.GetValue<double>() : (double?)null;
            var line = success
                ? $"HTTP {status}" + (seconds is { } s ? $" in {s:0.00} s" : string.Empty)
                : message ?? "error";
            list.Add((name, line, success && status == "200"));
        }

        return list;
    }

    private static async Task<JsonNode?> GetJsonAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Connects to Jellyfin on this machine but validates the certificate as a remote browser
    /// would, for the public hostname.
    /// </summary>
    private async Task<string> CheckCertificateLocallyAsync(string hostname, int httpsPort, CancellationToken cancellationToken)
    {
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, httpsPort, cancellationToken).ConfigureAwait(false);
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = hostname },
                cancellationToken).ConfigureAwait(false);

            var expires = ssl.RemoteCertificate is { } cert ? new X509Certificate2(cert).NotAfter : (DateTime?)null;
            return $"✅ Certificate valid for {hostname}" + (expires is { } e ? $", expires {e:yyyy-MM-dd}" : string.Empty);
        }
        catch (AuthenticationException ex)
        {
            return $"❌ Certificate not valid for {hostname}: {ex.Message}";
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            _logger.LogDebug(ex, "Local certificate check skipped");
            return $"⚠️ Certificate not checked (port {httpsPort} not reachable on this machine)";
        }
    }
}
