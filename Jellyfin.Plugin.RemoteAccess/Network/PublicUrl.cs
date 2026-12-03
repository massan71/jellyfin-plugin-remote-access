using Jellyfin.Plugin.RemoteAccess.Configuration;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.RemoteAccess.Network;

/// <summary>Address of the server as seen from the Internet.</summary>
public static class PublicUrl
{
    /// <summary>Port opened on the router: the configured one, or the same as the local HTTPS/HTTP port.</summary>
    public static int PublicPort(PluginConfiguration config, NetworkConfiguration network)
        => config.PublicPort > 0 ? config.PublicPort : LocalPort(network);

    /// <summary>Local port the router forwards to.</summary>
    public static int LocalPort(NetworkConfiguration network)
        => network.EnableHttps ? network.InternalHttpsPort : network.InternalHttpPort;

    /// <summary>
    /// For example https://myjellyfin.duckdns.org:8920 (with the Jellyfin base URL, if any).
    /// Null when no DDNS hostname is configured.
    /// </summary>
    public static string? Build(PluginConfiguration config, NetworkConfiguration network)
    {
        if (string.IsNullOrWhiteSpace(config.DdnsHostname))
        {
            return null;
        }

        var scheme = network.EnableHttps ? "https" : "http";
        var baseUrl = (network.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.Length > 0 && !baseUrl.StartsWith('/'))
        {
            baseUrl = "/" + baseUrl;
        }

        return $"{scheme}://{config.DdnsHostname.Trim()}:{PublicPort(config, network)}{baseUrl}";
    }
}
