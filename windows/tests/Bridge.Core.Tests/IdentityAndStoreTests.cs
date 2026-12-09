using Bridge.Core.Devices;
using Bridge.Core.Identity;
using Bridge.Core.Protocol;
using Bridge.Core.Sync;

namespace Bridge.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bridge-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

public class IdentityTests
{
    [Fact]
    public void CertificateMatchesFingerprintAndHasPrivateKey()
    {
        using var identity = DeviceIdentity.Create("PC");
        Assert.Equal(identity.Fingerprint, Fingerprints.Of(identity.Certificate));
        Assert.True(identity.Certificate.HasPrivateKey);
        Assert.Equal(64, identity.Fingerprint.Length);
    }

    [Fact]
    public void StoreReloadsTheSameIdentity()
    {
        using var dir = new TempDir();
        var store = new IdentityStore(dir.Path, new PlainKeyProtector());
        using var first = store.LoadOrCreate("PC");
        using var second = new IdentityStore(dir.Path, new PlainKeyProtector()).LoadOrCreate("Other name");

        Assert.Equal(first.DeviceId, second.DeviceId);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.Equal("PC", second.Name);
    }

    [Fact]
    public void RefusesAKeyProtectedWithAnotherScheme()
    {
        using var dir = new TempDir();
        using (new IdentityStore(dir.Path, new PlainKeyProtector()).LoadOrCreate("PC")) { }
        var other = new IdentityStore(dir.Path, new FakeProtector());
        Assert.Throws<InvalidDataException>(() => other.LoadOrCreate("PC"));
    }

    [Fact]
    public void ProtectorIsAppliedOnSave()
    {
        using var dir = new TempDir();
        using var identity = new IdentityStore(dir.Path, new FakeProtector()).LoadOrCreate("PC");
        var json = File.ReadAllText(System.IO.Path.Combine(dir.Path, "identity.json"));
        Assert.Contains("\"Protection\": \"fake\"", json);
        using var reloaded = new IdentityStore(dir.Path, new FakeProtector()).LoadOrCreate("PC");
        Assert.Equal(identity.Fingerprint, reloaded.Fingerprint);
    }

    [Fact]
    public void DpapiRoundTripsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return; // DPAPI only exists on Windows; CI runs this on windows-latest.
        var protector = new DpapiKeyProtector();
        byte[] secret = [1, 2, 3, 4, 5];
        var sealedBytes = protector.Protect(secret);
        Assert.NotEqual(secret, sealedBytes);
        Assert.Equal(secret, protector.Unprotect(sealedBytes));
    }

    private sealed class FakeProtector : IKeyProtector
    {
        public string Scheme => "fake";
        public byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] data) => Protect(data);
    }
}

public class PairedDeviceStoreTests
{
    private static PairedDevice Device(string id, string fp) =>
        new(id, "Phone " + id, DevicePlatform.Ios, fp, DateTimeOffset.UtcNow);

    [Fact]
    public void PersistsAcrossInstances()
    {
        using var dir = new TempDir();
        new PairedDeviceStore(dir.Path).Upsert(Device("p1", "fp1"));
        var reloaded = new PairedDeviceStore(dir.Path);
        Assert.Equal("p1", reloaded.FindByFingerprint("fp1")?.DeviceId);
        Assert.Equal(DevicePlatform.Ios, reloaded.FindById("p1")?.Platform);
    }

    [Fact]
    public void RepairingWithANewKeyReplacesTheOldEntry()
    {
        using var dir = new TempDir();
        var store = new PairedDeviceStore(dir.Path);
        store.Upsert(Device("p1", "old"));
        store.Upsert(Device("p1", "new"));

        Assert.Null(store.FindByFingerprint("old"));
        Assert.NotNull(store.FindByFingerprint("new"));
        Assert.Single(store.All);
    }

    [Fact]
    public void RemoveRaisesChanged()
    {
        using var dir = new TempDir();
        var store = new PairedDeviceStore(dir.Path);
        store.Upsert(Device("p1", "fp1"));
        int changes = 0;
        store.Changed += () => changes++;

        Assert.True(store.Remove("p1"));
        Assert.False(store.Remove("p1"));
        Assert.Equal(1, changes);
        Assert.Empty(store.All);
    }
}

public class OutboundQueueTests
{
    [Fact]
    public void NewerClipReplacesOlderUnackedClip()
    {
        var queue = new OutboundQueue();
        queue.Enqueue("p", Envelope.Create(MessageTypes.ClipPush, "pc", ClipFactory.Text("one")));
        var second = Envelope.Create(MessageTypes.ClipPush, "pc", ClipFactory.Text("two"));
        queue.Enqueue("p", second);

        Assert.Equal(second.Id, Assert.Single(queue.Pending("p")).Id);
    }

    [Fact]
    public void AckRemovesById()
    {
        var queue = new OutboundQueue();
        var env = Envelope.Create(MessageTypes.ClipPush, "pc", ClipFactory.Text("x"));
        queue.Enqueue("p", env);

        Assert.False(queue.Ack("p", "other"));
        Assert.True(queue.Ack("p", env.Id));
        Assert.Equal(0, queue.Count("p"));
    }

    [Fact]
    public void KeepsOnlyTheNewestItemsWhenFull()
    {
        var queue = new OutboundQueue(maxPerDevice: 3);
        var envelopes = Enumerable.Range(0, 5).Select(i => Envelope.Create("custom", "pc")).ToList();
        envelopes.ForEach(e => queue.Enqueue("p", e));

        Assert.Equal(envelopes.Skip(2).Select(e => e.Id), queue.Pending("p").Select(e => e.Id));
    }

    [Fact]
    public void QueuesArePerDevice()
    {
        var queue = new OutboundQueue();
        queue.Enqueue("a", Envelope.Create(MessageTypes.ClipPush, "pc", ClipFactory.Text("x")));
        Assert.Equal(1, queue.Count("a"));
        Assert.Equal(0, queue.Count("b"));
    }
}

public class ClipFactoryTests
{
    [Theory]
    [InlineData("https://example.com/a?b=c", ClipKind.Url)]
    [InlineData("http://localhost:8080", ClipKind.Url)]
    [InlineData("  https://example.com  ", ClipKind.Url)]
    [InlineData("ftp://example.com", ClipKind.Text)]
    [InlineData("just some words", ClipKind.Text)]
    [InlineData("example.com", ClipKind.Text)]
    public void DetectsUrls(string text, ClipKind expected)
    {
        Assert.Equal(expected, ClipFactory.Text(text).Kind);
    }

    [Fact]
    public void TextHashIsSha256OfUtf8()
    {
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", ClipFactory.Text("hello").Sha256);
    }

    [Fact]
    public void SmallImagesAreInline()
    {
        var clip = ClipFactory.Image(new byte[1000], "image/png");
        Assert.NotNull(clip.Data);
        Assert.Null(clip.BlobRef);
        Assert.Equal(1000, clip.Size);
    }

    [Fact]
    public void LargeImagesNeedABlob()
    {
        var bytes = new byte[ClipLimits.InlineImageBytes + 1];
        Assert.Throws<ArgumentNullException>(() => ClipFactory.Image(bytes, "image/png"));
        var clip = ClipFactory.Image(bytes, "image/png", "clip/ABC");
        Assert.Null(clip.Data);
        Assert.Equal("clip/ABC", clip.BlobRef);
    }

    [Fact]
    public void RejectsImagesOverTheClipLimit()
    {
        Assert.Throws<ArgumentException>(() => ClipFactory.Image(new byte[ClipLimits.MaxClipBytes + 1], "image/png", "clip/x"));
    }

    [Fact]
    public void EchoGuardRecognizesWhatBridgeApplied()
    {
        var guard = new EchoGuard();
        var hash = ClipFactory.HashText("from phone");
        Assert.False(guard.IsEcho(hash));
        guard.MarkApplied(hash);
        Assert.True(guard.IsEcho(hash));
        Assert.False(guard.IsEcho(ClipFactory.HashText("typed on pc")));
    }
}
