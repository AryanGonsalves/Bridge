using System.Drawing;
using System.Drawing.Imaging;

namespace Bridge.Windows;

internal static class ImageConvert
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Returns PNG bytes for the Windows clipboard. PNG passes through; JPEG, GIF, BMP and TIFF are converted.
    /// HEIC is not decodable by GDI+, so the iPhone app converts photos before sending. Returns null if unsupported.
    /// </summary>
    public static byte[]? ToPng(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(PngSignature)) return bytes;
        try
        {
            using var input = new MemoryStream(bytes);
            using var image = Image.FromStream(input);
            using var output = new MemoryStream();
            image.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
