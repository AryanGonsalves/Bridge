using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Bridge.Core.Protocol;

namespace Bridge.Core.Pairing;

/// <summary>What the PC's QR code encodes. The phone pins <see cref="Fingerprint"/> on its first connection.</summary>
public sealed record QrPayload(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("id")] string DeviceId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("fp")] string Fingerprint,
    [property: JsonPropertyName("addrs")] IReadOnlyList<string> Addresses,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("secret")] string Secret,
    [property: JsonPropertyName("exp")] long ExpiresAtMs);

/// <summary>Phone to PC, POST /v1/pair, over TLS with the phone's client certificate.</summary>
public sealed record PairRequest(
    string DeviceId,
    string Name,
    DevicePlatform Platform,
    string Proof);

/// <summary>PC to phone. The phone checks <see cref="Proof"/> and shows <see cref="Confirm"/>.</summary>
public sealed record PairResponse(
    string DeviceId,
    string Name,
    string Confirm,
    string Proof);

/// <summary>
/// The math both sides run. Proofs show each side knows the one-time QR secret and binds it to both
/// key fingerprints, so a device on the same Wi-Fi without the QR code cannot pair or sit in the middle.
/// </summary>
public static class PairingCrypto
{
    public const string ClientLabel = "bridge-pair-v1-client";
    public const string ServerLabel = "bridge-pair-v1-server";
    public const string ConfirmLabel = "bridge-confirm-v1";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(16);

    public static string ClientProof(byte[] secret, string phoneFingerprint, string pcFingerprint) =>
        Proof(secret, ClientLabel, phoneFingerprint, pcFingerprint);

    public static string ServerProof(byte[] secret, string phoneFingerprint, string pcFingerprint) =>
        Proof(secret, ServerLabel, phoneFingerprint, pcFingerprint);

    private static string Proof(byte[] secret, string label, string phoneFp, string pcFp)
    {
        var message = Encoding.UTF8.GetBytes($"{label}|{phoneFp}|{pcFp}");
        return Base64Url.Encode(HMACSHA256.HashData(secret, message));
    }

    public static bool ProofEquals(string expected, string actual)
    {
        var a = Encoding.ASCII.GetBytes(expected);
        var b = Encoding.ASCII.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>6-digit code both screens show. Same on both sides regardless of who computes it.</summary>
    public static string ConfirmationCode(string fingerprintA, string fingerprintB)
    {
        var ordered = string.CompareOrdinal(fingerprintA, fingerprintB) <= 0
            ? $"{fingerprintA}|{fingerprintB}"
            : $"{fingerprintB}|{fingerprintA}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{ConfirmLabel}|{ordered}"));
        var number = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return number.ToString("D6");
    }
}

/// <summary>A single-use pairing window opened when the PC shows a QR code.</summary>
public sealed class PairingSession
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time;
    private int _used;

    public byte[] Secret { get; }
    public DateTimeOffset ExpiresAt { get; }

    public PairingSession(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Secret = PairingCrypto.NewSecret();
        ExpiresAt = _time.GetUtcNow() + Lifetime;
    }

    public bool IsExpired => _time.GetUtcNow() >= ExpiresAt;
    public bool IsUsed => Volatile.Read(ref _used) == 1;

    /// <summary>Claims the session. Returns false if it was already used or has expired.</summary>
    public bool TryClaim() => !IsExpired && Interlocked.Exchange(ref _used, 1) == 0;

    public QrPayload ToQrPayload(string deviceId, string name, string fingerprint, IReadOnlyList<string> addresses, int port) =>
        new(1, deviceId, name, fingerprint, addresses, port, Base64Url.Encode(Secret), ExpiresAt.ToUnixTimeMilliseconds());
}

/// <summary>
/// The text inside the pairing QR code: <c>bridge://pair?d=&lt;base64url JSON&gt;</c>. A link, not raw JSON, so the
/// iPhone's Camera app opens Bridge directly once the app registers the <c>bridge</c> URL scheme.
/// </summary>
public static class PairingLink
{
    public const string Prefix = "bridge://pair?d=";

    public static string Create(QrPayload payload) =>
        Prefix + Base64Url.Encode(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload));

    public static QrPayload Parse(string link)
    {
        if (!link.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("Not a Bridge pairing link.");
        return System.Text.Json.JsonSerializer.Deserialize<QrPayload>(Base64Url.Decode(link[Prefix.Length..]))
               ?? throw new FormatException("Empty pairing link.");
    }
}

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }
}
