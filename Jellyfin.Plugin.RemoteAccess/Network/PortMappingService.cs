using Microsoft.Extensions.Logging;
using Mono.Nat;

namespace Jellyfin.Plugin.RemoteAccess.Network;

/// <summary>
/// Apre e chiude la porta sul router tramite UPnP / NAT-PMP (libreria Mono.Nat).
/// Sostituisce il port forwarding automatico rimosso da Jellyfin 10.11.
/// </summary>
public class PortMappingService
{
    private const string MappingDescription = "Jellyfin (Remote Access Wizard)";

    private readonly ILogger<PortMappingService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private INatDevice? _device;
    private Mapping? _activeMapping;
    private bool _orphansCleaned;

    public PortMappingService(ILogger<PortMappingService> logger)
    {
        _logger = logger;
    }

    /// <summary>Porta pubblica attualmente mappata, se presente.</summary>
    public int? ActivePublicPort => _activeMapping?.PublicPort;

    /// <summary>Cerca un router UPnP/NAT-PMP sulla rete locale.</summary>
    public async Task<INatDevice?> DiscoverAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_device is not null)
        {
            return _device;
        }

        var found = new TaskCompletionSource<INatDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFound(object? sender, DeviceEventArgs e) => found.TrySetResult(e.Device);

        NatUtility.DeviceFound += OnFound;
        try
        {
            NatUtility.StartDiscovery();
            var winner = await Task.WhenAny(found.Task, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
            _device = winner == found.Task ? found.Task.Result : null;
            if (_device is not null)
            {
                _logger.LogInformation("Trovato router {Type} a {Address}", _device.NatProtocol, _device.DeviceEndpoint);
            }

            return _device;
        }
        catch (TaskCanceledException)
        {
            return null;
        }
        finally
        {
            NatUtility.DeviceFound -= OnFound;
            NatUtility.StopDiscovery();
        }
    }

    /// <summary>Crea (o rinnova) la mappatura TCP privata -> pubblica.</summary>
    public async Task<bool> EnsureMappingAsync(int privatePort, int publicPort, int lifetimeSeconds, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var device = await DiscoverAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if (device is null)
            {
                _logger.LogWarning("Nessun router UPnP/NAT-PMP disponibile: impossibile aprire la porta {Port}", publicPort);
                return false;
            }

            // La porta è cambiata (es. HTTP → HTTPS, o porta pubblica modificata): chiudi la vecchia.
            if (_activeMapping is { } previous
                && (previous.PublicPort != publicPort || previous.PrivatePort != privatePort))
            {
                await TryDeleteAsync(device, previous).ConfigureAwait(false);
                _activeMapping = null;
            }

            // Una volta per avvio: chiudi le porte lasciate aperte da configurazioni precedenti
            // (mappature permanenti, crash, porta cambiata a server spento).
            if (!_orphansCleaned)
            {
                await RemoveOrphanMappingsAsync(device, privatePort, publicPort).ConfigureAwait(false);
                _orphansCleaned = true;
            }

            var requested = new Mapping(Protocol.Tcp, privatePort, publicPort, lifetimeSeconds, MappingDescription);
            try
            {
                _activeMapping = await device.CreatePortMapAsync(requested).ConfigureAwait(false);
            }
            catch (MappingException ex) when (device.NatProtocol == NatProtocol.Upnp && lifetimeSeconds > 0)
            {
                // Molti router UPnP accettano solo mappature permanenti (errore 725
                // OnlyPermanentLeasesSupported) e Mono.Nat non lo gestisce: riprova con durata 0.
                // Solo per UPnP: in NAT-PMP una durata 0 significa "cancella la mappatura".
                _logger.LogWarning(
                    "Il router ha rifiutato una mappatura a tempo (errore {Code}: {Message}), riprovo con una permanente",
                    ex.ErrorCode,
                    ex.ErrorText);
                var permanent = new Mapping(Protocol.Tcp, privatePort, publicPort, 0, MappingDescription);
                _activeMapping = await device.CreatePortMapAsync(permanent).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Porta {Public} -> {Private} aperta sul router via {Protocol}",
                publicPort,
                privatePort,
                device.NatProtocol);
            return true;
        }
        catch (MappingException ex)
        {
            _logger.LogError(
                ex,
                "Il router ha rifiutato la mappatura della porta {Port} (errore {Code}: {Message})",
                publicPort,
                ex.ErrorCode,
                ex.ErrorText);
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Rimuove dal router le mappature create da questo plugin con porte diverse da quelle attuali.
    /// Solo UPnP permette di elencare le mappature; con NAT-PMP non serve, perché scadono da sole.
    /// Nota: se più server sulla stessa rete usano il plugin, ognuno deve usare porte pubbliche diverse.
    /// </summary>
    private async Task RemoveOrphanMappingsAsync(INatDevice device, int privatePort, int publicPort)
    {
        if (device.NatProtocol != NatProtocol.Upnp)
        {
            return;
        }

        Mapping[] existing;
        try
        {
            existing = await device.GetAllMappingsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Il router non permette di elencare le mappature: salto la pulizia");
            return;
        }

        foreach (var mapping in existing)
        {
            if (mapping.Protocol == Protocol.Tcp
                && mapping.Description == MappingDescription
                && (mapping.PublicPort != publicPort || mapping.PrivatePort != privatePort))
            {
                await TryDeleteAsync(device, mapping).ConfigureAwait(false);
            }
        }
    }

    private async Task TryDeleteAsync(INatDevice device, Mapping mapping)
    {
        try
        {
            await device.DeletePortMapAsync(mapping).ConfigureAwait(false);
            _logger.LogInformation(
                "Porta {Public} -> {Private} non più usata, chiusa sul router",
                mapping.PublicPort,
                mapping.PrivatePort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossibile chiudere la vecchia porta {Port} sul router", mapping.PublicPort);
        }
    }

    /// <summary>Rimuove la mappatura creata dal plugin.</summary>
    public async Task RemoveMappingAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_device is null || _activeMapping is null)
            {
                return;
            }

            await _device.DeletePortMapAsync(_activeMapping).ConfigureAwait(false);
            _logger.LogInformation("Porta {Port} chiusa sul router", _activeMapping.PublicPort);
            _activeMapping = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chiusura della porta sul router non riuscita");
        }
        finally
        {
            _lock.Release();
        }
    }
}
