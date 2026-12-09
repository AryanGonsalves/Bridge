using System.Buffers.Binary;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bridge.Net.Tests;

public class SafeFileNameTests
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../Windows/evil.exe", "evil.exe")]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("C:\\Users\\me\\notes.txt", "notes.txt")]
    [InlineData("what?.txt", "what_.txt")]
    [InlineData("a<b>c|d.txt", "a_b_c_d.txt")]
    [InlineData("...", "file")]
    [InlineData("", "file")]
    [InlineData("trailing. ", "trailing")]
    public void StripsPathsAndInvalidCharacters(string input, string expected)
    {
        Assert.Equal(expected, TransferStore.SafeFileName(input));
    }

    [Fact]
    public void CapsLength()
    {
        Assert.Equal(200, TransferStore.SafeFileName(new string('x', 500)).Length);
    }

    [Fact]
    public void UniqueSavePathNeverOverwrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-net-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TransferStore(dir);
            var first = store.UniqueSavePath("photo.jpg");
            File.WriteAllText(first, "1");
            var second = store.UniqueSavePath("photo.jpg");
            File.WriteAllText(second, "2");
            var third = store.UniqueSavePath("photo.jpg");

            Assert.Equal("photo.jpg", Path.GetFileName(first));
            Assert.Equal("photo (1).jpg", Path.GetFileName(second));
            Assert.Equal("photo (2).jpg", Path.GetFileName(third));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ClipBlobsRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-net-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TransferStore(dir);
            var blobRef = store.AddClipBlob([1, 2, 3], "image/png");
            Assert.StartsWith("clip/", blobRef);
            var blob = store.GetClipBlob(blobRef["clip/".Length..]);
            Assert.Equal(new byte[] { 1, 2, 3 }, blob?.Bytes);
            Assert.Equal("image/png", blob?.Mime);
            Assert.Null(store.GetClipBlob("missing"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class ContentRangeTests
{
    [Theory]
    [InlineData("bytes 0-99/1000", 0L)]
    [InlineData("bytes 1048576-2097151/3145745", 1048576L)]
    [InlineData("bytes 5-*/10", 5L)]
    public void ParsesStart(string header, long expected)
    {
        Assert.Equal(expected, BridgeServer.ParseContentRangeStart(header));
    }

    [Theory]
    [InlineData("")]
    [InlineData("items 0-1/2")]
    [InlineData("bytes */1000")]
    public void ReturnsNullWhenAbsentOrInvalid(string header)
    {
        Assert.Null(BridgeServer.ParseContentRangeStart(header));
    }
}

public class AddressRankTests
{
    [Theory]
    [InlineData("192.168.1.20", 0)]
    [InlineData("10.0.0.5", 1)]
    [InlineData("172.20.1.1", 2)]
    [InlineData("8.8.8.8", 3)]
    [InlineData("100.70.38.58", 4)]
    public void PrefersHomeNetworkAddresses(string ip, int rank) =>
        Assert.Equal(rank, NetworkInfo.Rank(System.Net.IPAddress.Parse(ip)));
}

public class MimeTypeTests
{
    [Theory]
    [InlineData("a.PNG", "image/png")]
    [InlineData("b.heic", "image/heic")]
    [InlineData("c.unknown", "application/octet-stream")]
    [InlineData("noext", "application/octet-stream")]
    public void MapsExtensions(string name, string mime) => Assert.Equal(mime, MimeTypes.For(name));
}

public class MdnsTests
{
    private static MdnsAdvertiser Advertiser() => new("Aryan's PC", "0123456789abcdef", 47820, NullLogger.Instance);

    private static byte[] Query(string name, ushort type)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }); // id 0, flags 0 (query), 1 question
        ms.Write(MdnsAdvertiser.EncodeName(name));
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail, type);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..], 1);
        ms.Write(tail);
        return ms.ToArray();
    }

    [Fact]
    public void AnswersServiceBrowse()
    {
        Assert.True(Advertiser().IsQueryForUs(Query("_bridge._tcp.local", 12), out _));
    }

    [Fact]
    public void AnswersInstanceSrvAndHostA()
    {
        var adv = Advertiser();
        Assert.True(adv.IsQueryForUs(Query("Aryan's PC._bridge._tcp.local", 33), out _));
        Assert.True(adv.IsQueryForUs(Query("bridge-01234567.local", 1), out _));
    }

    [Fact]
    public void IgnoresOtherServicesAndResponses()
    {
        var adv = Advertiser();
        Assert.False(adv.IsQueryForUs(Query("_airplay._tcp.local", 12), out _));
        var response = Query("_bridge._tcp.local", 12);
        response[2] = 0x84; // QR bit set
        Assert.False(adv.IsQueryForUs(response, out _));
    }

    [Fact]
    public void ReadsCompressedNames()
    {
        // "local" at offset 0, then "_tcp" + pointer to offset 0.
        byte[] packet = [5, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', 0,
                         4, (byte)'_', (byte)'t', (byte)'c', (byte)'p', 0xC0, 0x00];
        int offset = 7;
        Assert.Equal("_tcp.local", MdnsAdvertiser.ReadName(packet, ref offset));
        Assert.Equal(packet.Length, offset);
    }

    [Fact]
    public void RejectsPointerLoops()
    {
        byte[] packet = [0xC0, 0x00];
        int offset = 0;
        Assert.Throws<FormatException>(() => MdnsAdvertiser.ReadName(packet, ref offset));
    }

    [Fact]
    public void ResponseIsAnAuthoritativeAnswerWithServiceRecords()
    {
        var response = Advertiser().BuildResponse(0, ttlScale: 1);
        Assert.Equal(0x8400, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2)));
        Assert.True(BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6)) >= 4); // PTR, PTR, SRV, TXT (+ A records)
    }

    [Theory]
    [InlineData("my.pc", "mypc")]
    [InlineData("", "Bridge PC")]
    public void InstanceLabelsHaveNoDots(string name, string expected)
    {
        Assert.Equal(expected, MdnsAdvertiser.InstanceLabel(name));
    }

    [Fact]
    public void InstanceLabelFitsInADnsLabel()
    {
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(MdnsAdvertiser.InstanceLabel(new string('é', 100))) <= 63);
    }
}
