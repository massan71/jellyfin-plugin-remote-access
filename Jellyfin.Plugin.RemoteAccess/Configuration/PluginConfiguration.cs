using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.RemoteAccess.Configuration;

/// <summary>How the server is made reachable from the Internet.</summary>
public enum AccessMethod
{
    /// <summary>No remote access managed by the plugin.</summary>
    None = 0,

    /// <summary>Automatic port forwarding via UPnP / NAT-PMP (needs a public IP, no CGNAT).</summary>
    PortMapping = 1,

    /// <summary>Tailscale Funnel (works behind CGNAT, limited bandwidth). Phase 2.</summary>
    TailscaleFunnel = 2,

    /// <summary>Relay on the user's VPS (WireGuard / frp). Phase 2.</summary>
    VpsRelay = 3
}

/// <summary>Allowed values for <see cref="PluginConfiguration.DdnsProvider"/>.</summary>
public static class DdnsProviders
{
    public const string None = "none";
    public const string DuckDns = "duckdns";
    public const string Cloudflare = "cloudflare";
}

/// <summary>Saved plugin configuration.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Chosen access method (by the wizard or manually).</summary>
    public AccessMethod Method { get; set; } = AccessMethod.None;

    /// <summary>Public port to open on the router (0 = same as the local HTTPS/HTTP port).</summary>
    public int PublicPort { get; set; }

    /// <summary>UPnP mapping lifetime in seconds; renewed halfway through.</summary>
    public int MappingLifetimeSeconds { get; set; } = 3600;

    /// <summary>Service used to find the public IP.</summary>
    public string PublicIpEndpoint { get; set; } = "https://api.ipify.org";

    // --- DDNS ---

    /// <summary>DNS provider: see <see cref="DdnsProviders"/>.</summary>
    public string DdnsProvider { get; set; } = DdnsProviders.None;

    /// <summary>Public hostname, e.g. "myjellyfin.duckdns.org".</summary>
    public string DdnsHostname { get; set; } = string.Empty;

    /// <summary>DNS provider token (stored in the server configuration).</summary>
    public string DdnsToken { get; set; } = string.Empty;

    /// <summary>Last IP published successfully.</summary>
    public string LastPublishedIp { get; set; } = string.Empty;

    /// <summary>Time of the last successful DDNS update.</summary>
    public DateTime? LastDdnsUpdateUtc { get; set; }

    /// <summary>Last DDNS error, empty if everything is fine.</summary>
    public string LastDdnsError { get; set; } = string.Empty;

    // --- Let's Encrypt certificate (DNS-01) ---

    /// <summary>Obtain and renew a Let's Encrypt certificate via DNS-01.</summary>
    public bool EnableAcme { get; set; }

    /// <summary>Email for ACME registration (expiry notices).</summary>
    public string AcmeEmail { get; set; } = string.Empty;

    /// <summary>The administrator accepted the Let's Encrypt terms.</summary>
    public bool AcmeAcceptTerms { get; set; }

    /// <summary>Use the Let's Encrypt staging environment (untrusted certificates, looser limits).</summary>
    public bool AcmeUseStaging { get; set; }

    /// <summary>Expiry date of the current certificate.</summary>
    public DateTime? CertificateExpiresUtc { get; set; }

    /// <summary>Last issuance attempt, to stay within Let's Encrypt rate limits.</summary>
    public DateTime? LastAcmeAttemptUtc { get; set; }

    /// <summary>Last ACME error, empty if everything is fine.</summary>
    public string LastAcmeError { get; set; } = string.Empty;

    /// <summary>Restart Jellyfin by itself to load a new certificate (at night, when nobody is watching).</summary>
    public bool AutoRestartForCertificate { get; set; } = true;

    /// <summary>A new certificate was written and Jellyfin has not restarted since.</summary>
    public bool CertificateRestartPending { get; set; }

    // --- Published address and reachability ---

    /// <summary>Address the plugin added to Jellyfin's "Published server URIs" (external=…), to replace or remove it later.</summary>
    public string PublishedServerUri { get; set; } = string.Empty;

    /// <summary>Check every 6 hours that the server answers from the Internet, and notify when it stops.</summary>
    public bool EnableReachabilityMonitor { get; set; } = true;

    /// <summary>Time of the last reachability test.</summary>
    public DateTime? LastReachabilityCheckUtc { get; set; }

    /// <summary>Result of the last reachability test (null = never run).</summary>
    public bool? LastReachabilityOk { get; set; }

    /// <summary>Summary of the last reachability test.</summary>
    public string LastReachabilityDetail { get; set; } = string.Empty;

    // --- Security ---

    /// <summary>Suggested maximum bitrate for remote users (bit/s), 0 = leave unchanged.</summary>
    public int RemoteBitrateLimit { get; set; } = 8_000_000;

    // --- Notifications (ntfy) and login protection ---

    /// <summary>ntfy server, empty = https://ntfy.sh.</summary>
    public string NtfyServer { get; set; } = string.Empty;

    /// <summary>ntfy topic. On ntfy.sh anyone who knows it can read it: it must be hard to guess.</summary>
    public string NtfyTopic { get; set; } = string.Empty;

    /// <summary>Optional ntfy access token (protected topics or self-hosted servers).</summary>
    public string NtfyToken { get; set; } = string.Empty;

    /// <summary>Send a notification for every login from outside the home network.</summary>
    public bool NotifyRemoteLogins { get; set; } = true;

    /// <summary>
    /// Block logins from outside the home network on devices that were never approved,
    /// and send an approval link via ntfy.
    /// </summary>
    public bool RequireDeviceApproval { get; set; }
}
