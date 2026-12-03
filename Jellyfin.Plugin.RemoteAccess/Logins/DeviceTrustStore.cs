using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Logins;

/// <summary>A device allowed to sign in from outside the home network.</summary>
public sealed class TrustedDevice
{
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    public string DeviceId { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public string Client { get; set; } = string.Empty;

    public DateTime AddedUtc { get; set; }

    /// <summary>How the device was trusted: "home network", "approved", "existing".</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>
/// Trusted devices (user + device id), saved in trusted-devices.json in the plugin data folder.
/// Kept out of the plugin configuration so that saving the dashboard form cannot overwrite it.
/// </summary>
public class DeviceTrustStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly ILogger<DeviceTrustStore> _logger;
    private List<TrustedDevice>? _devices;

    public DeviceTrustStore(ILogger<DeviceTrustStore> logger)
    {
        _logger = logger;
    }

    private static string FilePath => Path.Combine(Plugin.Instance!.DataFolderPath, "trusted-devices.json");

    public IReadOnlyList<TrustedDevice> GetAll()
    {
        lock (_lock)
        {
            return Load().OrderBy(d => d.UserName).ThenBy(d => d.DeviceName).ToList();
        }
    }

    public bool IsTrusted(Guid userId, string deviceId)
    {
        lock (_lock)
        {
            return Load().Any(d => d.UserId == userId && d.DeviceId == deviceId);
        }
    }

    /// <summary>Adds the device; returns false if it was already trusted.</summary>
    public bool Add(TrustedDevice device)
    {
        lock (_lock)
        {
            var devices = Load();
            if (devices.Any(d => d.UserId == device.UserId && d.DeviceId == device.DeviceId))
            {
                return false;
            }

            devices.Add(device);
            Save(devices);
            return true;
        }
    }

    /// <summary>Adds several devices with a single write; returns how many were new.</summary>
    public int AddRange(IEnumerable<TrustedDevice> newDevices)
    {
        lock (_lock)
        {
            var devices = Load();
            var added = 0;
            foreach (var device in newDevices)
            {
                if (!devices.Any(d => d.UserId == device.UserId && d.DeviceId == device.DeviceId))
                {
                    devices.Add(device);
                    added++;
                }
            }

            if (added > 0)
            {
                Save(devices);
            }

            return added;
        }
    }

    public bool Remove(Guid userId, string deviceId)
    {
        lock (_lock)
        {
            var devices = Load();
            if (devices.RemoveAll(d => d.UserId == userId && d.DeviceId == deviceId) == 0)
            {
                return false;
            }

            Save(devices);
            return true;
        }
    }

    private List<TrustedDevice> Load()
    {
        if (_devices is not null)
        {
            return _devices;
        }

        try
        {
            _devices = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<List<TrustedDevice>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Start empty: at worst, devices have to be approved again.
            _logger.LogError(ex, "Cannot read {Path}", FilePath);
            _devices = [];
        }

        return _devices;
    }

    private void Save(List<TrustedDevice> devices)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(devices, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Cannot save {Path}", FilePath);
        }
    }
}
