using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bridge.Core.Identity;

/// <summary>
/// A device's long-lived identity: a stable device ID and a P-256 key pair.
/// The TLS certificate is derived from the key, so pinning the key fingerprint pins the device.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    private X509Certificate2? _certificate;

    public string DeviceId { get; }
    public string Name { get; }
    public ECDsa Key { get; }

    /// <summary>Lowercase hex SHA-256 of the SubjectPublicKeyInfo.</summary>
    public string Fingerprint { get; }

    private DeviceIdentity(string deviceId, string name, ECDsa key)
    {
        DeviceId = deviceId;
        Name = name;
        Key = key;
        Fingerprint = Fingerprints.Of(key.ExportSubjectPublicKeyInfo());
    }

    public static DeviceIdentity Create(string name) =>
        new(Guid.NewGuid().ToString("N"), name, ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static DeviceIdentity FromPkcs8(string deviceId, string name, ReadOnlySpan<byte> pkcs8)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        return new DeviceIdentity(deviceId, name, key);
    }

    public byte[] ExportPkcs8() => Key.ExportPkcs8PrivateKey();

    /// <summary>
    /// Self-signed certificate over the identity key, for TLS. Re-imported through PKCS#12 because
    /// SChannel on Windows cannot use certificates whose private key is ephemeral.
    /// </summary>
    public X509Certificate2 Certificate => _certificate ??= BuildCertificate();

    private X509Certificate2 BuildCertificate()
    {
        var request = new CertificateRequest($"CN=Bridge {DeviceId}", Key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false)); // server + client auth

        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        var pfx = cert.Export(X509ContentType.Pkcs12);
#pragma warning disable SYSLIB0057 // X509CertificateLoader is .NET 9+; this constructor is the .NET 8 path.
        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
#pragma warning restore SYSLIB0057
    }

    public void Dispose()
    {
        _certificate?.Dispose();
        Key.Dispose();
    }
}

public static class Fingerprints
{
    public static string Of(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    public static string Of(X509Certificate2 certificate) =>
        Of(certificate.PublicKey.ExportSubjectPublicKeyInfo());

    /// <summary>Groups a fingerprint for display: "ab12 cd34 ...".</summary>
    public static string Pretty(string fingerprint) =>
        string.Join(' ', Enumerable.Range(0, fingerprint.Length / 4).Select(i => fingerprint.Substring(i * 4, 4)));
}
