using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Bridge.Core.Devices;
using Bridge.Core.Identity;
using Bridge.Core.Pairing;
using Bridge.Core.Protocol;
using Bridge.Core.Sync;

namespace Bridge.Net.Tests;

/// <summary>Starts a real server on loopback and talks to it the way the iPhone app will.</summary>
public sealed class ServerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bridge-server-" + Guid.NewGuid().ToString("N"));
    private DeviceIdentity _pc = null!;
    private DeviceIdentity _phone = null!;
    private BridgeServer _server = null!;

    public async Task InitializeAsync()
    {
        _pc = DeviceIdentity.Create("Test PC");
        _phone = DeviceIdentity.Create("Test Phone");
        _server = new BridgeServer(new BridgeServerOptions
        {
            Port = 0,
            DataDirectory = Path.Combine(_root, "data"),
            SaveDirectory = Path.Combine(_root, "save"),
            LoopbackOnly = true,
            EnableMdns = false,
            AutoAcceptFiles = true,
        }, _pc, new PairedDeviceStore(Path.Combine(_root, "data")));
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _pc.Dispose();
        _phone.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private HttpClient Client(DeviceIdentity? identity = null)
    {
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && Fingerprints.Of(cert) == _pc.Fingerprint,
        };
        if (identity is not null) handler.ClientCertificates.Add(identity.Certificate);
        return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{_server.Port}") };
    }

    private async Task<HttpResponseMessage> PairAsync(QrPayload qr, string? proofOverride = null)
    {
        using var http = Client(_phone);
        var proof = proofOverride ?? PairingCrypto.ClientProof(Base64Url.Decode(qr.Secret), _phone.Fingerprint, qr.Fingerprint);
        return await http.PostAsJsonAsync("/v1/pair",
            new PairRequest(_phone.DeviceId, _phone.Name, DevicePlatform.Ios, proof), ProtocolJson.Options);
    }

    private async Task<ClientWebSocket> ConnectAsync(DeviceIdentity identity)
    {
        var ws = new ClientWebSocket();
        ws.Options.ClientCertificates = new X509CertificateCollection { identity.Certificate };
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            cert is not null && Fingerprints.Of(new X509Certificate2(cert)) == _pc.Fingerprint;
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{_server.Port}/v1/ws"), CancellationToken.None);
        return ws;
    }

    private static async Task SendAsync(ClientWebSocket ws, Envelope envelope) =>
        await ws.SendAsync(Encoding.UTF8.GetBytes(envelope.Serialize()), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<Envelope> ReceiveAsync(ClientWebSocket ws, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var buffer = new byte[1 << 20];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, cts.Token);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return Envelope.Parse(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private async Task<ClientWebSocket> PairAndConnectAsync()
    {
        var response = await PairAsync(_server.BeginPairing());
        response.EnsureSuccessStatusCode();
        var ws = await ConnectAsync(_phone);
        await SendAsync(ws, Envelope.Create(MessageTypes.Hello, _phone.DeviceId,
            new HelloBody("Test Phone", DevicePlatform.Ios, "0.1.0", Capabilities.All)));
        var hello = await ReceiveAsync(ws);
        Assert.Equal(MessageTypes.Hello, hello.Type);
        Assert.Equal(DevicePlatform.Windows, hello.GetBody<HelloBody>().Platform);
        return ws;
    }

    [Fact]
    public async Task InfoExposesTheFingerprint()
    {
        using var http = Client();
        var info = await http.GetFromJsonAsync<Dictionary<string, object>>("/v1/info");
        Assert.Equal(_pc.Fingerprint, info?["fp"]?.ToString());
    }

    [Fact]
    public async Task PairingSucceedsOnceWithMatchingProofsAndCode()
    {
        var qr = _server.BeginPairing();
        var response = await PairAsync(qr);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<PairResponse>(ProtocolJson.Options);

        Assert.Equal(PairingCrypto.ConfirmationCode(_phone.Fingerprint, _pc.Fingerprint), body!.Confirm);
        Assert.Equal(PairingCrypto.ServerProof(Base64Url.Decode(qr.Secret), _phone.Fingerprint, _pc.Fingerprint), body.Proof);
        Assert.NotNull(_server.Devices.FindByFingerprint(_phone.Fingerprint));

        var again = await PairAsync(qr);
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode);
    }

    [Fact]
    public async Task PairingRejectsWrongProof()
    {
        var response = await PairAsync(_server.BeginPairing(), proofOverride: "wrong");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_server.Devices.All);
    }

    [Fact]
    public async Task PairingCanBeDeclined()
    {
        _server.ConfirmPairing = _ => Task.FromResult(false);
        var response = await PairAsync(_server.BeginPairing());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_server.Devices.All);
    }

    [Fact]
    public async Task PairingWithoutAWindowIsGone()
    {
        var response = await PairAsync(new QrPayload(1, "x", "x", _pc.Fingerprint, [], 0, Base64Url.Encode(new byte[16]), 0));
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task UnpairedDevicesCannotConnect()
    {
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(_phone));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task ClipboardTextIsDeliveredAndAcked()
    {
        using var ws = await PairAndConnectAsync();
        var received = new TaskCompletionSource<ClipReceived>();
        _server.ClipboardReceived += c => received.TrySetResult(c);

        var push = Envelope.Create(MessageTypes.ClipPush, _phone.DeviceId, ClipFactory.Text("hello pc"));
        await SendAsync(ws, push);

        var ack = await ReceiveAsync(ws);
        Assert.Equal(MessageTypes.ClipAck, ack.Type);
        Assert.Equal(push.Id, ack.GetBody<ClipAckBody>().Id);
        Assert.Equal("hello pc", (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).Clip.Text);
    }

    [Fact]
    public async Task TamperedClipGetsAnError()
    {
        using var ws = await PairAndConnectAsync();
        await SendAsync(ws, Envelope.Create(MessageTypes.ClipPush, _phone.DeviceId,
            new ClipPushBody(ClipKind.Text, new string('0', 64), Text: "tampered")));
        var reply = await ReceiveAsync(ws);
        Assert.Equal(MessageTypes.Error, reply.Type);
        Assert.Equal("bad_message", reply.GetBody<ErrorBody>().Code);
    }

    [Fact]
    public async Task PingGetsPong()
    {
        using var ws = await PairAndConnectAsync();
        await SendAsync(ws, Envelope.Create(MessageTypes.Ping, _phone.DeviceId));
        Assert.Equal(MessageTypes.Pong, (await ReceiveAsync(ws)).Type);
    }

    [Fact]
    public async Task PcClipboardReachesThePhoneAndClearsOnAck()
    {
        using var ws = await PairAndConnectAsync();
        await _server.SendClipTextAsync("from pc");
        var push = await ReceiveAsync(ws);
        Assert.Equal("from pc", push.GetBody<ClipPushBody>().Text);
        Assert.Equal(1, _server.PendingFor(_phone.DeviceId));

        await SendAsync(ws, Envelope.Create(MessageTypes.ClipAck, _phone.DeviceId, new ClipAckBody(push.Id)));
        await SendAsync(ws, Envelope.Create(MessageTypes.Ping, _phone.DeviceId));
        await ReceiveAsync(ws); // pong: the ack before it has been processed
        Assert.Equal(0, _server.PendingFor(_phone.DeviceId));
    }

    [Fact]
    public async Task FileUploadResumesAndVerifiesChecksum()
    {
        using var ws = await PairAndConnectAsync();
        var data = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var meta = new FileMeta("data.bin", data.Length, "application/octet-stream", ClipFactory.HashBytes(data));
        var offer = Envelope.Create(MessageTypes.FileOffer, _phone.DeviceId, new FileOfferBody([meta]));
        await SendAsync(ws, offer);

        var accept = (await ReceiveAsync(ws)).GetBody<FileAcceptBody>();
        var url = Assert.Single(accept.UploadUrls!);
        using var http = Client(_phone);

        var first = new ByteArrayContent(data[..100_000]);
        first.Headers.TryAddWithoutValidation("Content-Range", $"bytes 0-99999/{data.Length}");
        (await http.PutAsync(url, first)).EnsureSuccessStatusCode();

        var wrongStart = new ByteArrayContent(data[200_000..]);
        wrongStart.Headers.TryAddWithoutValidation("Content-Range", $"bytes 200000-299999/{data.Length}");
        Assert.Equal(HttpStatusCode.Conflict, (await http.PutAsync(url, wrongStart)).StatusCode);

        var rest = new ByteArrayContent(data[100_000..]);
        rest.Headers.TryAddWithoutValidation("Content-Range", $"bytes 100000-299999/{data.Length}");
        (await http.PutAsync(url, rest)).EnsureSuccessStatusCode();

        var done = (await ReceiveAsync(ws)).GetBody<FileDoneBody>();
        Assert.True(Assert.Single(done.Results).Ok);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(_root, "save", "data.bin")));
    }

    [Fact]
    public async Task OtherDevicesCannotDownloadSomeoneElsesFiles()
    {
        using var ws = await PairAndConnectAsync();
        var file = Path.Combine(_root, "secret.txt");
        File.WriteAllText(file, "secret");
        var transfer = await _server.SendFilesAsync(_phone.DeviceId, [file]);
        await ReceiveAsync(ws); // the offer

        using var stranger = DeviceIdentity.Create("Stranger");
        using var http = Client(stranger);
        var response = await http.GetAsync($"/v1/blob/out/{transfer.OfferId}/0");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        using var phoneHttp = Client(_phone);
        Assert.Equal("secret", await phoneHttp.GetStringAsync($"/v1/blob/out/{transfer.OfferId}/0"));
    }

    [Fact]
    public async Task UnpairingClosesTheConnection()
    {
        using var ws = await PairAndConnectAsync();
        Assert.True(await _server.UnpairAsync(_phone.DeviceId));

        var buffer = new byte[1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await ws.ReceiveAsync(buffer, cts.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
    }
}
