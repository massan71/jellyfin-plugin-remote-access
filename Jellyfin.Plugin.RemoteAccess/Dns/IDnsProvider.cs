using System.Net;

namespace Jellyfin.Plugin.RemoteAccess.Dns;

/// <summary>
/// Provider DNS usato sia per il DDNS (record A) sia per la verifica DNS-01 di Let's Encrypt (record TXT).
/// </summary>
public interface IDnsProvider
{
    /// <summary>Nome mostrato nei log.</summary>
    string Name { get; }

    /// <summary>Punta <paramref name="hostname"/> all'indirizzo <paramref name="address"/>.</summary>
    Task UpdateAddressAsync(string hostname, IPAddress address, CancellationToken cancellationToken);

    /// <summary>
    /// Pubblica il record TXT <c>_acme-challenge.&lt;hostname&gt;</c>.
    /// Restituisce un identificativo da passare a <see cref="ClearAcmeTxtAsync"/>.
    /// </summary>
    Task<string?> SetAcmeTxtAsync(string hostname, string value, CancellationToken cancellationToken);

    /// <summary>Rimuove il record TXT creato da <see cref="SetAcmeTxtAsync"/>.</summary>
    Task ClearAcmeTxtAsync(string hostname, string? handle, CancellationToken cancellationToken);
}

/// <summary>Errore restituito da un provider DNS, con messaggio leggibile per la dashboard.</summary>
public class DnsProviderException : Exception
{
    public DnsProviderException(string message)
        : base(message)
    {
    }
}
