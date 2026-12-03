using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Network;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Services;

/// <summary>Jellyfin settings the plugin keeps in line with remote access.</summary>
public class ServerSettings
{
    private const string ExternalPrefix = "external=";

    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<ServerSettings> _logger;

    public ServerSettings(IServerConfigurationManager serverConfig, ILogger<ServerSettings> logger)
    {
        _serverConfig = serverConfig;
        _logger = logger;
    }

    /// <summary>Current server-wide bitrate limit for remote clients (bit/s, 0 = none).</summary>
    public int RemoteBitrateLimit => _serverConfig.Configuration.RemoteClientBitrateLimit;

    /// <summary>Applies the plugin's remote bitrate limit to Jellyfin. 0 leaves Jellyfin's value unchanged.</summary>
    public void ApplyRemoteBitrateLimit(int bitsPerSecond)
    {
        if (bitsPerSecond <= 0 || _serverConfig.Configuration.RemoteClientBitrateLimit == bitsPerSecond)
        {
            return;
        }

        _serverConfig.Configuration.RemoteClientBitrateLimit = bitsPerSecond;
        _serverConfig.SaveConfiguration();
        _logger.LogInformation("Remote bitrate limit set to {Bitrate} bit/s", bitsPerSecond);
    }

    /// <summary>
    /// Keeps "external=https://host:port" in Jellyfin's published server URIs, so remote clients
    /// receive the public address. Entries written by the administrator are left alone.
    /// </summary>
    public void KeepPublishedUrl(PluginConfiguration config)
    {
        var network = _serverConfig.GetNetworkConfiguration();
        var wanted = config.Method == AccessMethod.PortMapping ? PublicUrl.Build(config, network) : null;
        var entries = (network.PublishedServerUriBySubnet ?? []).ToList();
        var changed = false;

        // Remove our previous entry if it is no longer right.
        if (!string.IsNullOrEmpty(config.PublishedServerUri) && config.PublishedServerUri != wanted)
        {
            changed |= entries.Remove(ExternalPrefix + config.PublishedServerUri);
        }

        if (wanted is not null && !entries.Contains(ExternalPrefix + wanted))
        {
            if (entries.Any(e => e.StartsWith(ExternalPrefix, StringComparison.OrdinalIgnoreCase)
                || e.StartsWith("all=", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogDebug("Published server URI set by the administrator, left unchanged");
                wanted = null;
            }
            else
            {
                entries.Add(ExternalPrefix + wanted);
                changed = true;
            }
        }

        if (changed)
        {
            network.PublishedServerUriBySubnet = entries.ToArray();
            _serverConfig.SaveConfiguration("network", network);
            _logger.LogInformation("Published server URI for remote clients: {Uri}", wanted ?? "(removed)");
        }

        if (config.PublishedServerUri != (wanted ?? string.Empty))
        {
            config.PublishedServerUri = wanted ?? string.Empty;
            Plugin.Instance!.SaveConfiguration();
        }
    }
}
