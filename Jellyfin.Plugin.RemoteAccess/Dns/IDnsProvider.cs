using System.Net;

namespace Jellyfin.Plugin.RemoteAccess.Dns;

/// <summary>
/// DNS provider used both for DDNS (A record) and for the Let's Encrypt DNS-01 challenge (TXT record).
/// </summary>
public interface IDnsProvider
{
    /// <summary>Name shown in the logs.</summary>
    string Name { get; }

    /// <summary>Points <paramref name="hostname"/> to <paramref name="address"/>.</summary>
    Task UpdateAddressAsync(string hostname, IPAddress address, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes the <c>_acme-challenge.&lt;hostname&gt;</c> TXT record.
    /// Returns an identifier to pass to <see cref="ClearAcmeTxtAsync"/>.
    /// </summary>
    Task<string?> SetAcmeTxtAsync(string hostname, string value, CancellationToken cancellationToken);

    /// <summary>Removes the TXT record created by <see cref="SetAcmeTxtAsync"/>.</summary>
    Task ClearAcmeTxtAsync(string hostname, string? handle, CancellationToken cancellationToken);
}

/// <summary>Error returned by a DNS provider, with a readable message for the dashboard.</summary>
public class DnsProviderException : Exception
{
    public DnsProviderException(string message)
        : base(message)
    {
    }
}
