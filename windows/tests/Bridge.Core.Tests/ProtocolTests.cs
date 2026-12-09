using System.Text.Json;
using System.Text.RegularExpressions;
using Bridge.Core.Protocol;
using Bridge.Core.Routing;

namespace Bridge.Core.Tests;

public class EnvelopeTests
{
    [Fact]
    public void RoundTripsBodyWithCamelCaseEnums()
    {
        var hello = new HelloBody("Phone", DevicePlatform.Ios, "0.1.0", Capabilities.All);
        var json = Envelope.Create(MessageTypes.Hello, "dev1", hello).Serialize();

        Assert.Contains("\"platform\":\"ios\"", json);
        Assert.Contains("\"appVersion\":\"0.1.0\"", json);

        var parsed = Envelope.Parse(json);
        Assert.Equal(MessageTypes.Hello, parsed.Type);
        Assert.Equal("dev1", parsed.From);
        Assert.Equal(hello.Name, parsed.GetBody<HelloBody>().Name);
        Assert.Equal(DevicePlatform.Ios, parsed.GetBody<HelloBody>().Platform);
    }

    [Fact]
    public void OmitsNullFields()
    {
        var json = Envelope.Create(MessageTypes.ClipPush, "d", new ClipPushBody(ClipKind.Text, "ab", Text: "hi")).Serialize();
        Assert.DoesNotContain("blobRef", json);
        Assert.DoesNotContain("data", json);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"v\":2,\"id\":\"x\",\"type\":\"ping\",\"from\":\"d\",\"ts\":1,\"body\":{}}")]
    [InlineData("{\"v\":1,\"id\":\"x\",\"from\":\"d\",\"ts\":1,\"body\":{}}")]
    [InlineData("{\"v\":1,\"id\":\"x\",\"type\":\"ping\",\"ts\":1,\"body\":{}}")]
    public void RejectsBadFrames(string frame)
    {
        Assert.Throws<ProtocolException>(() => Envelope.Parse(frame));
    }

    [Fact]
    public void EmptyBodyDefaultsToObject()
    {
        var json = Envelope.Create(MessageTypes.Ping, "d").Serialize();
        Assert.Contains("\"body\":{}", json);
    }
}

public class UlidTests
{
    private static readonly Regex Pattern = new("^[0-9A-HJKMNP-TV-Z]{26}$");

    [Fact]
    public void HasCrockfordFormat()
    {
        for (int i = 0; i < 100; i++)
            Assert.Matches(Pattern, Ulid.NewUlid());
    }

    [Fact]
    public void SortsByTime()
    {
        var earlier = Ulid.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
        var later = Ulid.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_001));
        Assert.True(string.CompareOrdinal(earlier, later) < 0);
    }

    [Fact]
    public void IsUnique()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => Ulid.NewUlid()).ToHashSet();
        Assert.Equal(1000, ids.Count);
    }
}

public class MessageRouterTests
{
    private sealed class FakeContext : IMessageContext
    {
        public List<Envelope> Sent { get; } = [];
        public string DeviceId => "phone";
        public Task SendAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            Sent.Add(envelope);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DispatchesTypedBodies()
    {
        string? seen = null;
        var router = new MessageRouter().On<UrlOpenBody>(MessageTypes.UrlOpen, (_, body, _, _) =>
        {
            seen = body.Url;
            return Task.CompletedTask;
        });

        var handled = await router.DispatchAsync(
            Envelope.Create(MessageTypes.UrlOpen, "phone", new UrlOpenBody("https://example.com")), new FakeContext());

        Assert.True(handled);
        Assert.Equal("https://example.com", seen);
    }

    [Fact]
    public async Task IgnoresUnknownTypes()
    {
        Envelope? unknown = null;
        var router = new MessageRouter();
        router.UnknownMessage += e => unknown = e;

        var handled = await router.DispatchAsync(Envelope.Create("future.thing", "phone"), new FakeContext());

        Assert.False(handled);
        Assert.Equal("future.thing", unknown?.Type);
    }

    [Fact]
    public async Task HandlerCanReply()
    {
        var context = new FakeContext();
        var router = new MessageRouter().On(MessageTypes.Ping, (_, ctx, ct) => ctx.SendAsync(Envelope.Create(MessageTypes.Pong, "pc"), ct));

        await router.DispatchAsync(Envelope.Create(MessageTypes.Ping, "phone"), context);

        Assert.Equal(MessageTypes.Pong, Assert.Single(context.Sent).Type);
    }

    [Fact]
    public void BodyDeserializationFailureSurfaces()
    {
        var env = Envelope.Parse("{\"v\":1,\"id\":\"x\",\"type\":\"url.open\",\"from\":\"d\",\"ts\":1,\"body\":{\"url\":5}}");
        Assert.Throws<JsonException>(() => env.GetBody<UrlOpenBody>());
    }
}
