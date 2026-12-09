using System.Text.RegularExpressions;
using Bridge.Core.Identity;
using Bridge.Core.Pairing;

namespace Bridge.Core.Tests;

public class PairingCryptoTests
{
    private static readonly byte[] Secret = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
    private static readonly string FpA = new('a', 64);
    private static readonly string FpB = new('b', 64);

    // Vectors shared with tools/fakephone (Python) and the future iOS BridgeKit tests.
    // If these change, every client breaks: bump the protocol version instead.
    [Fact]
    public void MatchesCrossLanguageVectors()
    {
        Assert.Equal("xikdRK2AHhPLDV2jeWqVdsKapD3G_LW-nz9pa5PMRxU", PairingCrypto.ClientProof(Secret, FpA, FpB));
        Assert.Equal("LMruAv2GvOXdWh6sTP8caFO1neOAB8KcaDTTPhrL-TE", PairingCrypto.ServerProof(Secret, FpA, FpB));
        Assert.Equal("478527", PairingCrypto.ConfirmationCode(FpA, FpB));
    }

    [Fact]
    public void ConfirmationCodeIgnoresOrderAndHasSixDigits()
    {
        var a = DeviceIdentity.Create("a").Fingerprint;
        var b = DeviceIdentity.Create("b").Fingerprint;
        var code = PairingCrypto.ConfirmationCode(a, b);
        Assert.Equal(code, PairingCrypto.ConfirmationCode(b, a));
        Assert.Matches(new Regex("^[0-9]{6}$"), code);
    }

    [Fact]
    public void ClientAndServerProofsDiffer()
    {
        Assert.NotEqual(PairingCrypto.ClientProof(Secret, FpA, FpB), PairingCrypto.ServerProof(Secret, FpA, FpB));
    }

    [Fact]
    public void ProofBindsBothFingerprints()
    {
        Assert.NotEqual(PairingCrypto.ClientProof(Secret, FpA, FpB), PairingCrypto.ClientProof(Secret, FpB, FpA));
    }

    [Fact]
    public void ProofEqualsIsExact()
    {
        var proof = PairingCrypto.ClientProof(Secret, FpA, FpB);
        Assert.True(PairingCrypto.ProofEquals(proof, proof));
        Assert.False(PairingCrypto.ProofEquals(proof, proof[..^1] + "A"));
        Assert.False(PairingCrypto.ProofEquals(proof, proof[..^1]));
    }

    [Fact]
    public void Base64UrlRoundTrips()
    {
        byte[] data = [251, 255, 0, 1];
        Assert.Equal("-_8AAQ", Base64Url.Encode(data));
        Assert.Equal(data, Base64Url.Decode("-_8AAQ"));
        var random = PairingCrypto.NewSecret();
        Assert.Equal(random, Base64Url.Decode(Base64Url.Encode(random)));
    }
}

public class PairingLinkTests
{
    [Fact]
    public void RoundTrips()
    {
        var qr = new PairingSession().ToQrPayload("pc", "Desk", new string('c', 64), ["192.168.1.5"], 47820);
        var link = PairingLink.Create(qr);
        Assert.StartsWith("bridge://pair?d=", link);
        var parsed = PairingLink.Parse(link);
        Assert.Equal(qr.Secret, parsed.Secret);
        Assert.Equal(qr.Fingerprint, parsed.Fingerprint);
        Assert.Equal(qr.Addresses, parsed.Addresses);
    }

    [Fact]
    public void RejectsOtherText()
    {
        Assert.Throws<FormatException>(() => PairingLink.Parse("{\"v\":1}"));
    }
}

public class PairingSessionTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ClaimsOnlyOnce()
    {
        var session = new PairingSession();
        Assert.True(session.TryClaim());
        Assert.False(session.TryClaim());
        Assert.True(session.IsUsed);
    }

    [Fact]
    public void ExpiresAfterTwoMinutes()
    {
        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        var session = new PairingSession(time);
        time.Now += TimeSpan.FromSeconds(119);
        Assert.False(session.IsExpired);
        time.Now += TimeSpan.FromSeconds(1);
        Assert.True(session.IsExpired);
        Assert.False(session.TryClaim());
    }

    [Fact]
    public void QrPayloadCarriesSecretAndExpiry()
    {
        var time = new ManualTime(DateTimeOffset.FromUnixTimeMilliseconds(1_000_000));
        var session = new PairingSession(time);
        var qr = session.ToQrPayload("pc", "Desk", new string('c', 64), ["192.168.1.5"], 47820);

        Assert.Equal(1, qr.V);
        Assert.Equal(session.Secret, Base64Url.Decode(qr.Secret));
        Assert.Equal(1_000_000 + 120_000, qr.ExpiresAtMs);
        Assert.Equal(16, session.Secret.Length);
    }
}
