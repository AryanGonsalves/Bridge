using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bridge.Core.Protocol;

/// <summary>
/// One control-channel frame. Every WebSocket text message is exactly one envelope.
/// </summary>
public sealed record Envelope
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")] public int V { get; init; } = CurrentVersion;
    [JsonPropertyName("id")] public string Id { get; init; } = Ulid.NewUlid();
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("from")] public required string From { get; init; }
    [JsonPropertyName("ts")] public long Ts { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    [JsonPropertyName("body")] public JsonElement Body { get; init; } = EmptyBody;

    private static readonly JsonElement EmptyBody = JsonDocument.Parse("{}").RootElement.Clone();

    public static Envelope Create<TBody>(string type, string from, TBody body) => new()
    {
        Type = type,
        From = from,
        Body = JsonSerializer.SerializeToElement(body, ProtocolJson.Options),
    };

    public static Envelope Create(string type, string from) => new() { Type = type, From = from };

    public TBody GetBody<TBody>() =>
        Body.Deserialize<TBody>(ProtocolJson.Options)
        ?? throw new ProtocolException($"Message '{Type}' has an empty body.");

    public string Serialize() => JsonSerializer.Serialize(this, ProtocolJson.Options);

    public static Envelope Parse(string json)
    {
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(json, ProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("Frame is not valid JSON.", ex);
        }

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Type) || string.IsNullOrWhiteSpace(envelope.From))
            throw new ProtocolException("Frame is missing 'type' or 'from'.");
        if (envelope.V != CurrentVersion)
            throw new ProtocolException($"Unsupported protocol version {envelope.V}.");
        return envelope;
    }
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
    public ProtocolException(string message, Exception inner) : base(message, inner) { }
}
