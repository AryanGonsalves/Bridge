using System.Runtime.Versioning;
using System.Text.Json;

namespace Bridge.Core.Identity;

/// <summary>Encrypts the private key at rest. DPAPI on Windows; plain bytes elsewhere (dev and CI only).</summary>
public interface IKeyProtector
{
    string Scheme { get; }
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

[SupportedOSPlatform("windows")]
public sealed class DpapiKeyProtector : IKeyProtector
{
    private static readonly byte[] Entropy = "Bridge.Identity.v1"u8.ToArray();
    public string Scheme => "dpapi-user";
    public byte[] Protect(byte[] data) => Dpapi.Protect(data, Entropy);
    public byte[] Unprotect(byte[] data) => Dpapi.Unprotect(data, Entropy);
}

public sealed class PlainKeyProtector : IKeyProtector
{
    public string Scheme => "none";
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>Loads or creates the device identity in <c>identity.json</c> inside the data directory.</summary>
public sealed class IdentityStore
{
    private sealed record IdentityFile(string DeviceId, string Name, string Protection, string Key);

    private readonly string _path;
    private readonly IKeyProtector _protector;

    public IdentityStore(string dataDirectory, IKeyProtector? protector = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "identity.json");
        _protector = protector ?? DefaultProtector();
    }

    public static IKeyProtector DefaultProtector() =>
        OperatingSystem.IsWindows() ? new DpapiKeyProtector() : new PlainKeyProtector();

    public DeviceIdentity LoadOrCreate(string defaultName)
    {
        if (File.Exists(_path))
        {
            var file = JsonSerializer.Deserialize<IdentityFile>(File.ReadAllText(_path))
                       ?? throw new InvalidDataException("identity.json is empty.");
            if (file.Protection != _protector.Scheme)
                throw new InvalidDataException(
                    $"identity.json was protected with '{file.Protection}' but this machine uses '{_protector.Scheme}'.");
            var pkcs8 = _protector.Unprotect(Convert.FromBase64String(file.Key));
            return DeviceIdentity.FromPkcs8(file.DeviceId, file.Name, pkcs8);
        }

        var identity = DeviceIdentity.Create(defaultName);
        var record = new IdentityFile(
            identity.DeviceId,
            identity.Name,
            _protector.Scheme,
            Convert.ToBase64String(_protector.Protect(identity.ExportPkcs8())));
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
        return identity;
    }
}
