using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.RemoteAccess.Network;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Notifications;

/// <summary>A button in the notification that opens a link.</summary>
public sealed record NtfyAction(string Label, string Url);

/// <summary>Sends push notifications through ntfy (ntfy.sh or a self-hosted server).</summary>
public class NtfyNotifier
{
    /// <summary>Server used when none is configured.</summary>
    public const string DefaultServer = "https://ntfy.sh";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<NtfyNotifier> _logger;

    public NtfyNotifier(IHttpClientFactory httpClientFactory, ILogger<NtfyNotifier> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>True if a topic is configured.</summary>
    public static bool IsConfigured() => !string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.NtfyTopic);

    /// <summary>
    /// Publishes a notification. Returns null on success, otherwise the error message.
    /// Never throws: a failed notification must not break a login.
    /// </summary>
    public async Task<string?> SendAsync(
        string title,
        string message,
        int priority,
        IReadOnlyList<string> tags,
        IReadOnlyList<NtfyAction> actions,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || string.IsNullOrWhiteSpace(config.NtfyTopic))
        {
            return "ntfy topic not configured.";
        }

        var server = (string.IsNullOrWhiteSpace(config.NtfyServer) ? DefaultServer : config.NtfyServer.Trim()).TrimEnd('/');
        var body = new JsonObject
        {
            ["topic"] = config.NtfyTopic.Trim(),
            ["title"] = title,
            ["message"] = message,
            ["priority"] = priority,
            ["tags"] = new JsonArray(tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
            ["actions"] = new JsonArray(actions.Take(3).Select(a => (JsonNode?)new JsonObject
            {
                ["action"] = "view",
                ["label"] = a.Label,
                ["url"] = a.Url,
                ["clear"] = true
            }).ToArray())
        };

        try
        {
            // JSON publishing: POST to the server root with the topic in the body (keeps UTF-8 intact).
            using var request = new HttpRequestMessage(HttpMethod.Post, server + "/")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(config.NtfyToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.NtfyToken.Trim());
            }

            var http = _httpClientFactory.CreateClient(NetworkDiagnostics.HttpClientName);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (detail.Length > 200)
            {
                detail = detail[..200];
            }

            var error = $"ntfy answered {(int)response.StatusCode}: {detail}";
            _logger.LogWarning("Notification not sent: {Error}", error);
            return error;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Notification not sent");
            return "ntfy not reachable: " + ex.Message;
        }
    }
}
