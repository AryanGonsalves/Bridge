using System.Text.Json;
using Bridge.Core.Protocol;

namespace Bridge.Core.Devices;

public sealed record PairedDevice(
    string DeviceId,
    string Name,
    DevicePlatform Platform,
    string Fingerprint,
    DateTimeOffset PairedAt);

/// <summary>Paired devices, persisted to <c>devices.json</c>. Thread-safe.</summary>
public sealed class PairedDeviceStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, PairedDevice> _byFingerprint;

    public PairedDeviceStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "devices.json");
        _byFingerprint = Load();
    }

    public event Action? Changed;

    public IReadOnlyList<PairedDevice> All
    {
        get { lock (_gate) return _byFingerprint.Values.OrderBy(d => d.PairedAt).ToList(); }
    }

    public PairedDevice? FindByFingerprint(string fingerprint)
    {
        lock (_gate) return _byFingerprint.GetValueOrDefault(fingerprint);
    }

    public PairedDevice? FindById(string deviceId)
    {
        lock (_gate) return _byFingerprint.Values.FirstOrDefault(d => d.DeviceId == deviceId);
    }

    /// <summary>Adds or replaces a device. A device re-pairing with a new key replaces its old entry.</summary>
    public void Upsert(PairedDevice device)
    {
        lock (_gate)
        {
            foreach (var stale in _byFingerprint.Values.Where(d => d.DeviceId == device.DeviceId).ToList())
                _byFingerprint.Remove(stale.Fingerprint);
            _byFingerprint[device.Fingerprint] = device;
            Save();
        }
        Changed?.Invoke();
    }

    public bool Remove(string deviceId)
    {
        bool removed;
        lock (_gate)
        {
            var match = _byFingerprint.Values.FirstOrDefault(d => d.DeviceId == deviceId);
            removed = match is not null && _byFingerprint.Remove(match.Fingerprint);
            if (removed) Save();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    private Dictionary<string, PairedDevice> Load()
    {
        if (!File.Exists(_path)) return new();
        var list = JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(_path), ProtocolJson.Options) ?? [];
        return list.ToDictionary(d => d.Fingerprint);
    }

    private void Save()
    {
        var tmp = _path + ".tmp";
        var json = JsonSerializer.Serialize(_byFingerprint.Values.ToList(),
            new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = true });
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
