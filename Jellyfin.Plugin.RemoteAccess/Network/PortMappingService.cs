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
