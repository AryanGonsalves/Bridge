using Bridge.Core.Qr;

namespace Bridge.Core.Tests;

// Decoding is checked outside .NET: every version 1-40 at all ECC levels was decoded with ZXing during development.
// These tests pin the structure so regressions show up in CI.
public class QrCodeTests
{
    [Theory]
    [InlineData("hi", QrEcc.Medium, 1)]
    [InlineData("hello world, hello world, hel", QrEcc.Low, 2)]  // 29 bytes: over v1-L (17), fits v2-L (32)
    [InlineData("12345678901234", QrEcc.Medium, 1)]               // 14 bytes: exactly v1-M capacity
    [InlineData("123456789012345", QrEcc.Medium, 2)]              // 15 bytes: one over
    public void PicksTheSmallestVersion(string text, QrEcc ecc, int version)
    {
        var qr = QrCode.EncodeText(text, ecc);
        Assert.Equal(version, qr.Version);
        Assert.Equal(version * 4 + 17, qr.Size);
    }

    [Fact]
    public void HasFinderPatternsInThreeCorners()
    {
        var qr = QrCode.EncodeText("bridge pairing payload");
        foreach (var (cx, cy) in new[] { (3, 3), (qr.Size - 4, 3), (3, qr.Size - 4) })
        {
            Assert.True(qr[cx, cy]);           // center
            Assert.False(qr[cx + 2, cy]);      // light ring
            Assert.True(qr[cx + 3, cy]);       // dark outer ring
        }
    }

    [Fact]
    public void HasTimingPatterns()
    {
        var qr = QrCode.EncodeText("timing");
        for (int i = 8; i < qr.Size - 8; i++)
        {
            Assert.Equal(i % 2 == 0, qr[i, 6]);
            Assert.Equal(i % 2 == 0, qr[6, i]);
        }
    }

    [Fact]
    public void AlwaysDarkModuleIsSet()
    {
        var qr = QrCode.EncodeText("dark module check", QrEcc.High);
        Assert.True(qr[8, qr.Size - 8]);
    }

    [Fact]
    public void PairingPayloadFitsComfortably()
    {
        var payload = "{\"v\":1,\"id\":\"5f3c0e4a9b2d4c1e8f7a6b5c4d3e2f10\",\"name\":\"DESKTOP-I4H62GK\",\"fp\":\"" + new string('a', 64)
                      + "\",\"addrs\":[\"192.168.1.23\",\"10.0.0.5\"],\"port\":47820,\"secret\":\"AAECAwQFBgcICQoLDA0ODw\",\"exp\":1765247520000}";
        var link = "bridge://pair?d=" + Bridge.Core.Pairing.Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(payload));
        var qr = QrCode.EncodeText(link);
        Assert.True(qr.Version <= 17, $"version {qr.Version} would be hard to scan from a laptop screen");
    }

    [Fact]
    public void RejectsDataLongerThanVersion40()
    {
        Assert.Throws<ArgumentException>(() => QrCode.EncodeBytes(new byte[3000], QrEcc.Low));
        Assert.Equal(40, QrCode.EncodeBytes(new byte[2953], QrEcc.Low).Version); // max byte capacity at 40-L
    }

    [Fact]
    public void IsDeterministic()
    {
        var a = QrCode.EncodeText("same input");
        var b = QrCode.EncodeText("same input");
        Assert.Equal(a.ToSvg(), b.ToSvg());
        Assert.Equal(a.Mask, b.Mask);
    }

    [Fact]
    public void RendersTerminalAndSvg()
    {
        var qr = QrCode.EncodeText("render");
        var lines = qr.ToTerminalString(border: 2).TrimEnd('\n').Split('\n');
        Assert.Equal((qr.Size + 4 + 1) / 2, lines.Length);
        Assert.All(lines, l => Assert.Equal(qr.Size + 4, l.Length));
        Assert.StartsWith("<svg", qr.ToSvg());
    }
}
