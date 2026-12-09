namespace Bridge.Core.Protocol;

/// <summary>Message type strings for protocol v1. Unknown types are ignored by receivers.</summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string ClipPush = "clip.push";
    public const string ClipAck = "clip.ack";
    public const string FileOffer = "file.offer";
    public const string FileAccept = "file.accept";
    public const string FileReject = "file.reject";
    public const string FileDone = "file.done";
    public const string UrlOpen = "url.open";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Error = "error";
}

public static class Capabilities
{
    public const string ClipText = "clip.text";
    public const string ClipImage = "clip.image";
    public const string Files = "files";
    public const string Url = "url";

    public static readonly IReadOnlyList<string> All = [ClipText, ClipImage, Files, Url];
}
