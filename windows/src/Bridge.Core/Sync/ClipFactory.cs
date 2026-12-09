using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Protocol;

namespace Bridge.Core.Sync;

/// <summary>Builds clip.push bodies and the hashes used to stop echo loops between devices.</summary>
public static class ClipFactory
{
    public static ClipPushBody Text(string text)
    {
        var kind = Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? ClipKind.Url
            : ClipKind.Text;
        return new ClipPushBody(kind, HashText(text), Text: text, Size: Encoding.UTF8.GetByteCount(text));
    }

    /// <summary>Inline image when small; otherwise the caller hosts the bytes and passes a blob reference.</summary>
    public static ClipPushBody Image(byte[] bytes, string mime, string? blobRef = null)
    {
        if (bytes.LongLength > ClipLimits.MaxClipBytes)
            throw new ArgumentException("Image is larger than the clipboard limit; send it as a file.", nameof(bytes));

        var hash = HashBytes(bytes);
        return bytes.Length <= ClipLimits.InlineImageBytes
            ? new ClipPushBody(ClipKind.Image, hash, Mime: mime, Data: Convert.ToBase64String(bytes), Size: bytes.Length)
            : new ClipPushBody(ClipKind.Image, hash, Mime: mime,
                BlobRef: blobRef ?? throw new ArgumentNullException(nameof(blobRef), "Large images need a blob reference."),
                Size: bytes.Length);
    }

    public static string HashText(string text) => HashBytes(Encoding.UTF8.GetBytes(text));

    public static string HashBytes(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>
/// Remembers the hash of the last item written to the local clipboard by Bridge itself, so the
/// clipboard listener does not send it straight back to the device it came from.
/// </summary>
public sealed class EchoGuard
{
    private string? _lastApplied;

    public void MarkApplied(string sha256) => Volatile.Write(ref _lastApplied, sha256);

    /// <summary>True if this local clipboard change is the one Bridge just applied.</summary>
    public bool IsEcho(string sha256) => string.Equals(Volatile.Read(ref _lastApplied), sha256, StringComparison.Ordinal);
}
