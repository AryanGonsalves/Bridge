using System.Collections.Concurrent;
using System.Security.Cryptography;
using Bridge.Core.Protocol;

namespace Bridge.Net;

/// <summary>An accepted inbound offer (phone to PC) and the progress of each file.</summary>
public sealed class InboundTransfer
{
    public InboundTransfer(string offerId, string deviceId, IReadOnlyList<FileMeta> files, string partialDirectory)
    {
        OfferId = offerId;
        DeviceId = deviceId;
        Files = files;
        PartialDirectory = partialDirectory;
        Results = new FileResult?[files.Count];
        SavedPaths = new string?[files.Count];
    }

    public string OfferId { get; }
    public string DeviceId { get; }
    public IReadOnlyList<FileMeta> Files { get; }
    public string PartialDirectory { get; }
    public FileResult?[] Results { get; }
    public string?[] SavedPaths { get; }

    public string PartialPath(int index) => Path.Combine(PartialDirectory, $"{OfferId}-{index}.part");
    public bool IsComplete => Results.All(r => r is not null);
}

/// <summary>An outbound offer (PC to phone): the files the phone may download.</summary>
public sealed record OutboundTransfer(string OfferId, string DeviceId, IReadOnlyList<string> Paths, IReadOnlyList<FileMeta> Files);

/// <summary>Tracks transfers and short-lived clipboard blobs (large images).</summary>
public sealed class TransferStore
{
    private static readonly TimeSpan ClipBlobLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, InboundTransfer> _inbound = new();
    private readonly ConcurrentDictionary<string, OutboundTransfer> _outbound = new();
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string Mime, string? DeviceId, DateTimeOffset Expires)> _clipBlobs = new();

    public string SaveDirectory { get; }
    public string PartialDirectory { get; }

    public TransferStore(string saveDirectory)
    {
        SaveDirectory = saveDirectory;
        PartialDirectory = Path.Combine(saveDirectory, ".bridge-partial");
        Directory.CreateDirectory(PartialDirectory);
    }

    public InboundTransfer AddInbound(string offerId, string deviceId, IReadOnlyList<FileMeta> files)
    {
        var transfer = new InboundTransfer(offerId, deviceId, files, PartialDirectory);
        _inbound[offerId] = transfer;
        return transfer;
    }

    public InboundTransfer? GetInbound(string offerId) => _inbound.GetValueOrDefault(offerId);
    public void RemoveInbound(string offerId) => _inbound.TryRemove(offerId, out _);

    public OutboundTransfer AddOutbound(string deviceId, IReadOnlyList<string> paths)
    {
        var files = paths.Select(Describe).ToList();
        var transfer = new OutboundTransfer(Ulid.NewUlid(), deviceId, paths, files);
        _outbound[transfer.OfferId] = transfer;
        return transfer;
    }

    public OutboundTransfer? GetOutbound(string offerId) => _outbound.GetValueOrDefault(offerId);
    public void RemoveOutbound(string offerId) => _outbound.TryRemove(offerId, out _);

    /// <summary>Stores clipboard image bytes for the peer to fetch. Returns the blob reference.</summary>
    public string AddClipBlob(byte[] bytes, string mime, string? deviceId = null, string? id = null)
    {
        PruneClipBlobs();
        id ??= Ulid.NewUlid();
        _clipBlobs[id] = (bytes, mime, deviceId, DateTimeOffset.UtcNow + ClipBlobLifetime);
        return $"clip/{id}";
    }

    public (byte[] Bytes, string Mime)? GetClipBlob(string id)
    {
        PruneClipBlobs();
        return _clipBlobs.TryGetValue(id, out var blob) ? (blob.Bytes, blob.Mime) : null;
    }

    private void PruneClipBlobs()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _clipBlobs)
            if (value.Expires <= now) _clipBlobs.TryRemove(key, out _);
    }

    /// <summary>Picks a file name in the save folder that does not overwrite anything.</summary>
    public string UniqueSavePath(string requestedName)
    {
        var name = SafeFileName(requestedName);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var path = Path.Combine(SaveDirectory, name);
        for (int i = 1; File.Exists(path); i++)
            path = Path.Combine(SaveDirectory, $"{stem} ({i}){ext}");
        return path;
    }

    /// <summary>Strips directories and characters Windows does not allow, so a name cannot escape the folder.</summary>
    public static string SafeFileName(string name)
    {
        var justName = Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '|', '?', '*']));
        var cleaned = new string(justName.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (cleaned.Length == 0) cleaned = "file";
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }

    public static FileMeta Describe(string path)
    {
        var info = new FileInfo(path);
        using var stream = info.OpenRead();
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new FileMeta(info.Name, info.Length, MimeTypes.For(info.Name), hash);
    }
}

public static class MimeTypes
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv", [".json"] = "application/json",
        [".pdf"] = "application/pdf", [".zip"] = "application/zip",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".heic"] = "image/heic", [".webp"] = "image/webp", [".bmp"] = "image/bmp",
        [".mp4"] = "video/mp4", [".mov"] = "video/quicktime", [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    public static string For(string fileName) =>
        Map.TryGetValue(Path.GetExtension(fileName), out var mime) ? mime : "application/octet-stream";
}
