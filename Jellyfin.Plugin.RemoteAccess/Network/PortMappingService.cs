using Microsoft.Extensions.Logging;
using Mono.Nat;

namespace Jellyfin.Plugin.RemoteAccess.Network;

/// <summary>
/// Opens and closes the port on the router via UPnP / NAT-PMP (Mono.Nat library).
/// Replaces the automatic port forwarding removed in Jellyfin 10.11.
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

    /// <summary>Currently mapped public port, if any.</summary>
    public int? ActivePublicPort => _activeMapping?.PublicPort;

    /// <summary>Looks for a UPnP/NAT-PMP router on the local network.</summary>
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
                _logger.LogInformation("Found {Type} router at {Address}", _device.NatProtocol, _device.DeviceEndpoint);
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

    /// <summary>Creates (or renews) the private -> public TCP mapping.</summary>
    public async Task<bool> EnsureMappingAsync(int privatePort, int publicPort, int lifetimeSeconds, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var device = await DiscoverAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if (device is null)
            {
                _logger.LogWarning("No UPnP/NAT-PMP router available: cannot open port {Port}", publicPort);
                return false;
            }

            // The port changed (e.g. HTTP → HTTPS, or a different public port): close the old one.
            if (_activeMapping is { } previous
                && (previous.PublicPort != publicPort || previous.PrivatePort != privatePort))
            {
                await TryDeleteAsync(device, previous).ConfigureAwait(false);
                _activeMapping = null;
            }

            // Once per startup: close ports left open by previous configurations
            // (permanent mappings, crashes, port changed while the server was off).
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
                // Many UPnP routers only accept permanent mappings (error 725
                // OnlyPermanentLeasesSupported) and Mono.Nat does not handle it: retry with lifetime 0.
                // UPnP only: in NAT-PMP a lifetime of 0 means "delete the mapping".
                _logger.LogWarning(
                    "The router rejected a timed mapping (error {Code}: {Message}), retrying with a permanent one",
                    ex.ErrorCode,
                    ex.ErrorText);
                var permanent = new Mapping(Protocol.Tcp, privatePort, publicPort, 0, MappingDescription);
                _activeMapping = await device.CreatePortMapAsync(permanent).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Port {Public} -> {Private} opened on the router via {Protocol}",
                publicPort,
                privatePort,
                device.NatProtocol);
            return true;
        }
        catch (MappingException ex)
        {
            _logger.LogError(
                ex,
                "The router rejected the mapping for port {Port} (error {Code}: {Message})",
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
    /// Removes from the router the mappings created by this plugin whose ports differ from the current ones.
    /// Only UPnP can list mappings; NAT-PMP does not need it because mappings expire on their own.
    /// Note: if several servers on the same network use this plugin, each must use a different public port.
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
            _logger.LogDebug(ex, "The router does not allow listing mappings: skipping cleanup");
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
                "Port {Public} -> {Private} no longer used, closed on the router",
                mapping.PublicPort,
                mapping.PrivatePort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not close old port {Port} on the router", mapping.PublicPort);
        }
    }

    /// <summary>Removes the mapping created by the plugin.</summary>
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
            _logger.LogInformation("Port {Port} closed on the router", _activeMapping.PublicPort);
            _activeMapping = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Closing the port on the router failed");
        }
        finally
        {
            _lock.Release();
        }
    }
}
