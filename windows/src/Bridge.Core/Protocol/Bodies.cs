namespace Bridge.Core.Protocol;

public enum DevicePlatform { Windows, Ios, Ipados, Other }

public enum ClipKind { Text, Url, Image }

public sealed record HelloBody(
    string Name,
    DevicePlatform Platform,
    string AppVersion,
    IReadOnlyList<string> Capabilities);

/// <summary>
/// A clipboard item. Text and URLs travel in <see cref="Text"/>. Images up to
/// <see cref="ClipLimits.InlineImageBytes"/> travel base64 in <see cref="Data"/>;
/// larger images travel as a blob that the receiver fetches by <see cref="BlobRef"/>.
/// </summary>
public sealed record ClipPushBody(
    ClipKind Kind,
    string Sha256,
    string? Text = null,
    string? Mime = null,
    string? Data = null,
    string? BlobRef = null,
    long? Size = null);

public sealed record ClipAckBody(string Id);

public sealed record FileMeta(string Name, long Size, string Mime, string Sha256);

public sealed record FileOfferBody(IReadOnlyList<FileMeta> Files);

/// <summary>
/// Receiver accepts an offer. When the PC is the receiver it returns one upload path per file
/// (same order as the offer). When the phone is the receiver, <see cref="UploadUrls"/> is null and
/// the phone downloads each file from <c>/v1/blob/out/{offerId}/{index}</c> on the PC.
/// </summary>
public sealed record FileAcceptBody(string OfferId, IReadOnlyList<string>? UploadUrls = null);

/// <summary>Receiver declines an offer.</summary>
public sealed record FileRejectBody(string OfferId, string Reason);

public sealed record FileResult(string Name, bool Ok, string? Error = null);

public sealed record FileDoneBody(string OfferId, IReadOnlyList<FileResult> Results);

public sealed record UrlOpenBody(string Url, string? Title = null);

public sealed record ErrorBody(string Code, string Message, string? RefId = null);

public static class ClipLimits
{
    /// <summary>Images at or below this size are sent inline as base64.</summary>
    public const int InlineImageBytes = 256 * 1024;

    /// <summary>Clipboard items above this size go through file transfer instead.</summary>
    public const long MaxClipBytes = 10L * 1024 * 1024;
}
