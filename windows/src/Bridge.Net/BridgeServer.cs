using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bridge.Core.Devices;
using Bridge.Core.Identity;
using Bridge.Core.Pairing;
using Bridge.Core.Protocol;
using Bridge.Core.Routing;
using Bridge.Core.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bridge.Net;

public sealed record PairingApproval(string DeviceId, string Name, DevicePlatform Platform, string Fingerprint, string ConfirmationCode);

public sealed record ClipReceived(PairedDevice Device, ClipPushBody Clip, byte[]? ImageBytes);

public sealed record FileReceived(PairedDevice Device, FileMeta File, string SavedPath);

/// <summary>
/// The PC side of Bridge: one HTTPS listener serving the pairing endpoint, the WebSocket control channel
/// and blob transfers. Every endpoint except pairing requires the client certificate of a paired device.
/// </summary>
public sealed partial class BridgeServer : IAsyncDisposable
{
    private const int MaxFilesPerOffer = 100;
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    private readonly BridgeServerOptions _options;
    private readonly ConcurrentDictionary<string, DeviceConnection> _connections = new(StringComparer.Ordinal);
    private readonly OutboundQueue _queue = new();
    private readonly MessageRouter _router = new();
    private WebApplication? _app;
    private MdnsAdvertiser? _mdns;
    private ILogger _log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private PairingSession? _pairing;

    public DeviceIdentity Identity { get; }
    public PairedDeviceStore Devices { get; }
    public TransferStore Transfers { get; }
    public int Port { get; private set; }

    /// <summary>Called when a phone proves the QR secret. Return true to finish pairing. Default: approve.</summary>
    public Func<PairingApproval, Task<bool>> ConfirmPairing { get; set; } = _ => Task.FromResult(true);

    /// <summary>Called for each incoming file offer. Default: <see cref="BridgeServerOptions.AutoAcceptFiles"/>.</summary>
    public Func<PairedDevice, FileOfferBody, Task<bool>>? AcceptFileOffer { get; set; }

    public event Action<PairedDevice>? Paired;
    public event Action<DeviceConnection>? DeviceConnected;
    public event Action<PairedDevice>? DeviceDisconnected;
    public event Action<ClipReceived>? ClipboardReceived;
    public event Action<PairedDevice, UrlOpenBody>? UrlReceived;
    public event Action<FileReceived>? FileReceived;
    public event Action<PairedDevice, FileDoneBody>? OutboundTransferFinished;

    public BridgeServer(BridgeServerOptions options, DeviceIdentity identity, PairedDeviceStore devices)
    {
        _options = options;
        Identity = identity;
        Devices = devices;
        Transfers = new TransferStore(options.SaveDirectory);
        Devices.Changed += DropUnpairedConnections;
        RegisterHandlers();
    }

    public IReadOnlyCollection<DeviceConnection> Connections => _connections.Values.ToList();

    public async Task StartAsync(Action<ILoggingBuilder>? configureLogging = null, CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        if (configureLogging is not null) configureLogging(builder.Logging);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null; // only paired devices reach the blob endpoints
            void Https(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen) => listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = Identity.Certificate,
                ClientCertificateMode = ClientCertificateMode.AllowCertificate,
                // Self-signed by design: trust is the pinned fingerprint, checked per request.
                ClientCertificateValidation = (_, _, _) => true,
                SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            });

            if (_options.LoopbackOnly) kestrel.Listen(IPAddress.Loopback, _options.Port, Https);
            else kestrel.ListenAnyIP(_options.Port, Https);
        });

        var app = builder.Build();
        _log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Bridge");
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        MapEndpoints(app);

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _app = app;

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Port = new Uri(address.Replace("[::]", "localhost").Replace("0.0.0.0", "localhost")).Port;
        _log.LogInformation("Bridge listening on port {Port}, fingerprint {Fingerprint}", Port, Identity.Fingerprint);

        if (_options.EnableMdns && !_options.LoopbackOnly)
        {
            _mdns = new MdnsAdvertiser(Identity.Name, Identity.DeviceId, Port, _log);
            _mdns.Start();
        }
    }

    // ---------------------------------------------------------------- public API

    /// <summary>Opens a 2-minute, single-use pairing window and returns what the QR code should hold.</summary>
    public QrPayload BeginPairing()
    {
        var session = new PairingSession();
        _pairing = session;
        var addresses = _options.LoopbackOnly ? ["127.0.0.1"] : NetworkInfo.LanAddresses();
        return session.ToQrPayload(Identity.DeviceId, Identity.Name, Identity.Fingerprint, addresses, Port);
    }

    /// <summary>Sends text or a URL to every paired device. Devices that are offline get it when they reconnect.</summary>
    public Task SendClipTextAsync(string text) => BroadcastClipAsync(ClipFactory.Text(text));

    /// <summary>Sends an image to every paired device. Large images are served as a blob.</summary>
    public Task SendClipImageAsync(byte[] bytes, string mime)
    {
        string? blobRef = bytes.Length > ClipLimits.InlineImageBytes ? Transfers.AddClipBlob(bytes, mime) : null;
        return BroadcastClipAsync(ClipFactory.Image(bytes, mime, blobRef));
    }

    /// <summary>Asks connected devices to open a URL. Returns how many devices it reached.</summary>
    public async Task<int> SendUrlAsync(string url, string? title = null)
    {
        EnsureHttpUrl(url);
        var body = new UrlOpenBody(url, title);
        int sent = 0;
        foreach (var connection in Connections)
        {
            await connection.SendAsync(Envelope.Create(MessageTypes.UrlOpen, Identity.DeviceId, body)).ConfigureAwait(false);
            sent++;
        }
        return sent;
    }

    /// <summary>Offers files to a connected device. It downloads them from /v1/blob/out after accepting.</summary>
    public async Task<OutboundTransfer> SendFilesAsync(string deviceId, IReadOnlyList<string> paths)
    {
        if (!_connections.TryGetValue(deviceId, out var connection))
            throw new InvalidOperationException("That device is not connected.");
        if (paths.Count is 0 or > MaxFilesPerOffer)
            throw new ArgumentException($"Send between 1 and {MaxFilesPerOffer} files.", nameof(paths));

        var transfer = Transfers.AddOutbound(deviceId, paths);
        var offer = Envelope.Create(MessageTypes.FileOffer, Identity.DeviceId, new FileOfferBody(transfer.Files)) with { Id = transfer.OfferId };
        await connection.SendAsync(offer).ConfigureAwait(false);
        return transfer;
    }

    public async Task<bool> UnpairAsync(string deviceId)
    {
        if (_connections.TryRemove(deviceId, out var connection))
            await connection.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unpaired").ConfigureAwait(false);
        return Devices.Remove(deviceId);
    }

    public int PendingFor(string deviceId) => _queue.Count(deviceId);

    // ---------------------------------------------------------------- endpoints

    private void MapEndpoints(WebApplication app)
    {
        app.MapGet("/v1/info", () => Results.Json(new
        {
            v = Envelope.CurrentVersion,
            id = Identity.DeviceId,
            name = Identity.Name,
            fp = Identity.Fingerprint,
        }, ProtocolJson.Options));

        app.MapPost("/v1/pair", (Func<HttpContext, Task<IResult>>)HandlePairAsync);
        app.Map("/v1/ws", HandleWebSocketAsync);

        app.MapPut("/v1/blob/in/{offerId}/{index:int}", HandleInboundUploadAsync);
        app.MapGet("/v1/blob/in/{offerId}/{index:int}/status", HandleInboundStatusAsync);
        app.MapGet("/v1/blob/out/{offerId}/{index:int}", HandleOutboundDownloadAsync);
        app.MapPut("/v1/blob/clip/{id}", HandleClipUploadAsync);
        app.MapGet("/v1/blob/clip/{id}", HandleClipDownloadAsync);
    }

    private async Task<IResult> HandlePairAsync(HttpContext context)
    {
        var cert = await context.Connection.GetClientCertificateAsync().ConfigureAwait(false);
        if (cert is null) return Error(400, "client_cert_required", "Pairing needs the device's client certificate.");

        PairRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<PairRequest>(ProtocolJson.Options).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null || string.IsNullOrWhiteSpace(request.DeviceId) || string.IsNullOrWhiteSpace(request.Proof))
            return Error(400, "bad_request", "Missing deviceId or proof.");

        var session = _pairing;
        if (session is null || session.IsExpired || session.IsUsed)
            return Error(410, "pairing_closed", "No pairing window is open. Show a new QR code on the PC.");

        var phoneFp = Fingerprints.Of(cert);
        var expected = PairingCrypto.ClientProof(session.Secret, phoneFp, Identity.Fingerprint);
        if (!PairingCrypto.ProofEquals(expected, request.Proof))
        {
            _log.LogWarning("Pairing proof mismatch from {Remote}", context.Connection.RemoteIpAddress);
            return Error(403, "bad_proof", "Pairing proof did not match.");
        }
        if (!session.TryClaim())
            return Error(410, "pairing_closed", "This QR code was already used.");

        var code = PairingCrypto.ConfirmationCode(phoneFp, Identity.Fingerprint);
        var approval = new PairingApproval(request.DeviceId, SanitizeName(request.Name), request.Platform, phoneFp, code);
        if (!await ConfirmPairing(approval).ConfigureAwait(false))
            return Error(403, "pairing_declined", "Pairing was declined on the PC.");

        var device = new PairedDevice(request.DeviceId, approval.Name, request.Platform, phoneFp, DateTimeOffset.UtcNow);
        Devices.Upsert(device);
        Interlocked.CompareExchange(ref _pairing, null, session);
        _log.LogInformation("Paired with {Name} ({Platform})", device.Name, device.Platform);
        Paired?.Invoke(device);

        var response = new PairResponse(Identity.DeviceId, Identity.Name, code,
            PairingCrypto.ServerProof(session.Secret, phoneFp, Identity.Fingerprint));
        return Results.Json(response, ProtocolJson.Options);
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await using var connection = new DeviceConnection(device, socket);
        var aborted = context.RequestAborted;

        try
        {
            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(aborted))
            {
                helloTimeout.CancelAfter(HelloTimeout);
                var first = await connection.ReceiveAsync(helloTimeout.Token).ConfigureAwait(false);
                if (first is null) return;
                var hello = Envelope.Parse(first);
                if (hello.Type != MessageTypes.Hello)
                {
                    await connection.CloseAsync(WebSocketCloseStatus.ProtocolError, "hello first").ConfigureAwait(false);
                    return;
                }
                connection.Hello = hello.GetBody<HelloBody>();
            }

            await connection.SendAsync(Envelope.Create(MessageTypes.Hello, Identity.DeviceId,
                new HelloBody(Identity.Name, DevicePlatform.Windows, _options.AppVersion, Capabilities.All)), aborted).ConfigureAwait(false);

            if (_connections.TryGetValue(device.DeviceId, out var previous))
                await previous.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced").ConfigureAwait(false);
            _connections[device.DeviceId] = connection;
            _log.LogInformation("{Name} connected", device.Name);
            DeviceConnected?.Invoke(connection);

            foreach (var pending in _queue.Pending(device.DeviceId))
                await connection.SendAsync(pending, aborted).ConfigureAwait(false);

            while (!aborted.IsCancellationRequested)
            {
                var frame = await connection.ReceiveAsync(aborted).ConfigureAwait(false);
                if (frame is null) break;
                await HandleFrameAsync(connection, frame, aborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client went away or hello timed out.
        }
        catch (WebSocketException ex)
        {
            _log.LogDebug(ex, "WebSocket error for {Name}", device.Name);
        }
        catch (ProtocolException ex)
        {
            _log.LogWarning("Protocol error from {Name}: {Message}", device.Name, ex.Message);
            await connection.CloseAsync(WebSocketCloseStatus.ProtocolError, "protocol error").ConfigureAwait(false);
        }
        finally
        {
            if (_connections.TryGetValue(device.DeviceId, out var current) && ReferenceEquals(current, connection))
            {
                _connections.TryRemove(device.DeviceId, out _);
                _log.LogInformation("{Name} disconnected", device.Name);
                DeviceDisconnected?.Invoke(device);
            }
        }
    }

    private async Task HandleFrameAsync(DeviceConnection connection, string frame, CancellationToken ct)
    {
        Envelope envelope;
        try
        {
            envelope = Envelope.Parse(frame);
        }
        catch (ProtocolException ex)
        {
            await connection.SendAsync(Envelope.Create(MessageTypes.Error, Identity.DeviceId,
                new ErrorBody("bad_frame", ex.Message)), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await _router.DispatchAsync(envelope, connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ProtocolException or JsonException or ArgumentException or FormatException)
        {
            await connection.SendAsync(Envelope.Create(MessageTypes.Error, Identity.DeviceId,
                new ErrorBody("bad_message", ex.Message, envelope.Id)), ct).ConfigureAwait(false);
        }
    }

    private async Task<IResult> HandleInboundUploadAsync(HttpContext context, string offerId, int index)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null) return Results.Unauthorized();

        var transfer = Transfers.GetInbound(offerId);
        if (transfer is null || transfer.DeviceId != device.DeviceId || index < 0 || index >= transfer.Files.Count)
            return Results.NotFound();
        if (transfer.Results[index] is not null)
            return Error(409, "already_complete", "This file was already received.");

        var meta = transfer.Files[index];
        var partial = transfer.PartialPath(index);
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        long start = ParseContentRangeStart(context.Request.Headers.ContentRange.ToString()) ?? 0;
        if (start != have)
            return Results.Json(new { error = "range_mismatch", received = have }, ProtocolJson.Options, statusCode: 409);

        await using (var file = new FileStream(partial, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (file.Length + read > meta.Size)
                {
                    file.Close();
                    File.Delete(partial);
                    return Error(413, "too_large", "Upload is larger than the offered size.");
                }
                await file.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
            }
            have = file.Length;
        }

        if (have < meta.Size)
            return Results.Json(new { received = have, complete = false }, ProtocolJson.Options);

        string hash;
        await using (var check = File.OpenRead(partial))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(check).ConfigureAwait(false)).ToLowerInvariant();

        if (!string.Equals(hash, meta.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partial);
            transfer.Results[index] = new FileResult(meta.Name, false, "checksum_mismatch");
        }
        else
        {
            var saved = Transfers.UniqueSavePath(meta.Name);
            File.Move(partial, saved);
            transfer.SavedPaths[index] = saved;
            transfer.Results[index] = new FileResult(meta.Name, true);
            _log.LogInformation("Received {File} from {Name}", Path.GetFileName(saved), device.Name);
            FileReceived?.Invoke(new FileReceived(device, meta, saved));
        }

        if (transfer.IsComplete)
        {
            Transfers.RemoveInbound(offerId);
            if (_connections.TryGetValue(device.DeviceId, out var connection))
                await connection.SendAsync(Envelope.Create(MessageTypes.FileDone, Identity.DeviceId,
                    new FileDoneBody(offerId, transfer.Results.Select(r => r!).ToList()))).ConfigureAwait(false);
        }

        var result = transfer.Results[index]!;
        return Results.Json(new { received = have, complete = true, ok = result.Ok, error = result.Error }, ProtocolJson.Options,
            statusCode: result.Ok ? 200 : 422);
    }

    private async Task<IResult> HandleInboundStatusAsync(HttpContext context, string offerId, int index)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null) return Results.Unauthorized();
        var transfer = Transfers.GetInbound(offerId);
        if (transfer is null || transfer.DeviceId != device.DeviceId || index < 0 || index >= transfer.Files.Count)
            return Results.NotFound();
        var partial = transfer.PartialPath(index);
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        return Results.Json(new { received = have, complete = transfer.Results[index] is not null }, ProtocolJson.Options);
    }

    private async Task<IResult> HandleOutboundDownloadAsync(HttpContext context, string offerId, int index)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null) return Results.Unauthorized();
        var transfer = Transfers.GetOutbound(offerId);
        if (transfer is null || transfer.DeviceId != device.DeviceId || index < 0 || index >= transfer.Paths.Count)
            return Results.NotFound();
        var meta = transfer.Files[index];
        return Results.File(transfer.Paths[index], meta.Mime, meta.Name, enableRangeProcessing: true);
    }

    private async Task<IResult> HandleClipUploadAsync(HttpContext context, string id)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null) return Results.Unauthorized();
        if (!UlidPattern().IsMatch(id)) return Error(400, "bad_id", "Blob id must be a ULID.");

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > ClipLimits.MaxClipBytes)
                return Error(413, "too_large", "Clipboard items over 10 MB must be sent as files.");
            buffer.Write(chunk, 0, read);
        }
        var mime = string.IsNullOrWhiteSpace(context.Request.ContentType) ? "application/octet-stream" : context.Request.ContentType;
        var blobRef = Transfers.AddClipBlob(buffer.ToArray(), mime, device.DeviceId, id);
        return Results.Json(new { blobRef }, ProtocolJson.Options);
    }

    private async Task<IResult> HandleClipDownloadAsync(HttpContext context, string id)
    {
        var device = await AuthenticateAsync(context).ConfigureAwait(false);
        if (device is null) return Results.Unauthorized();
        var blob = Transfers.GetClipBlob(id);
        return blob is null ? Results.NotFound() : Results.Bytes(blob.Value.Bytes, blob.Value.Mime);
    }

    // ---------------------------------------------------------------- message handlers

    private void RegisterHandlers()
    {
        _router
            .On(MessageTypes.Ping, (env, ctx, ct) => ctx.SendAsync(Envelope.Create(MessageTypes.Pong, Identity.DeviceId), ct))
            .On(MessageTypes.Pong, (_, _, _) => Task.CompletedTask)
            .On(MessageTypes.Hello, (_, _, _) => Task.CompletedTask)
            .On<ClipAckBody>(MessageTypes.ClipAck, (_, body, ctx, _) =>
            {
                _queue.Ack(ctx.DeviceId, body.Id);
                return Task.CompletedTask;
            })
            .On<ClipPushBody>(MessageTypes.ClipPush, HandleClipPushAsync)
            .On<UrlOpenBody>(MessageTypes.UrlOpen, (_, body, ctx, _) =>
            {
                EnsureHttpUrl(body.Url);
                UrlReceived?.Invoke(DeviceOf(ctx), body);
                return Task.CompletedTask;
            })
            .On<FileOfferBody>(MessageTypes.FileOffer, HandleFileOfferAsync)
            .On<FileAcceptBody>(MessageTypes.FileAccept, (_, body, ctx, _) =>
            {
                _log.LogInformation("{Name} accepted offer {Offer}", DeviceOf(ctx).Name, body.OfferId);
                return Task.CompletedTask;
            })
            .On<FileRejectBody>(MessageTypes.FileReject, (_, body, ctx, _) =>
            {
                Transfers.RemoveOutbound(body.OfferId);
                _log.LogInformation("{Name} declined offer {Offer}: {Reason}", DeviceOf(ctx).Name, body.OfferId, body.Reason);
                return Task.CompletedTask;
            })
            .On<FileDoneBody>(MessageTypes.FileDone, (_, body, ctx, _) =>
            {
                Transfers.RemoveOutbound(body.OfferId);
                OutboundTransferFinished?.Invoke(DeviceOf(ctx), body);
                return Task.CompletedTask;
            })
            .On<ErrorBody>(MessageTypes.Error, (_, body, ctx, _) =>
            {
                _log.LogWarning("{Name} reported {Code}: {Message}", DeviceOf(ctx).Name, body.Code, body.Message);
                return Task.CompletedTask;
            });

        _router.UnknownMessage += env => _log.LogDebug("Ignoring unknown message type {Type}", env.Type);
    }

    private async Task HandleClipPushAsync(Envelope envelope, ClipPushBody clip, IMessageContext ctx, CancellationToken ct)
    {
        byte[]? image = null;
        switch (clip.Kind)
        {
            case ClipKind.Text or ClipKind.Url:
                if (clip.Text is null) throw new ProtocolException("Text clip without text.");
                if (!string.Equals(ClipFactory.HashText(clip.Text), clip.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("Clip checksum mismatch.");
                break;

            case ClipKind.Image:
                if (clip.Data is not null) image = Convert.FromBase64String(clip.Data);
                else if (clip.BlobRef is { } blobRef && blobRef.StartsWith("clip/", StringComparison.Ordinal))
                    image = Transfers.GetClipBlob(blobRef["clip/".Length..])?.Bytes
                            ?? throw new ProtocolException("Clip blob not found; upload it before sending clip.push.");
                else throw new ProtocolException("Image clip needs data or blobRef.");

                if (!string.Equals(ClipFactory.HashBytes(image), clip.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("Clip checksum mismatch.");
                break;
        }

        ClipboardReceived?.Invoke(new ClipReceived(DeviceOf(ctx), clip, image));
        await ctx.SendAsync(Envelope.Create(MessageTypes.ClipAck, Identity.DeviceId, new ClipAckBody(envelope.Id)), ct).ConfigureAwait(false);
    }

    private async Task HandleFileOfferAsync(Envelope envelope, FileOfferBody offer, IMessageContext ctx, CancellationToken ct)
    {
        var device = DeviceOf(ctx);
        if (offer.Files.Count is 0 or > MaxFilesPerOffer || offer.Files.Any(f => f.Size < 0 || string.IsNullOrWhiteSpace(f.Sha256)))
        {
            await ctx.SendAsync(Envelope.Create(MessageTypes.FileReject, Identity.DeviceId,
                new FileRejectBody(envelope.Id, "invalid_offer")), ct).ConfigureAwait(false);
            return;
        }

        bool accept = AcceptFileOffer is not null
            ? await AcceptFileOffer(device, offer).ConfigureAwait(false)
            : _options.AutoAcceptFiles;

        if (!accept)
        {
            await ctx.SendAsync(Envelope.Create(MessageTypes.FileReject, Identity.DeviceId,
                new FileRejectBody(envelope.Id, "declined")), ct).ConfigureAwait(false);
            return;
        }

        Transfers.AddInbound(envelope.Id, device.DeviceId, offer.Files);
        var urls = Enumerable.Range(0, offer.Files.Count).Select(i => $"/v1/blob/in/{envelope.Id}/{i}").ToList();
        await ctx.SendAsync(Envelope.Create(MessageTypes.FileAccept, Identity.DeviceId,
            new FileAcceptBody(envelope.Id, urls)), ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- helpers

    private async Task BroadcastClipAsync(ClipPushBody body)
    {
        foreach (var device in Devices.All)
        {
            var envelope = Envelope.Create(MessageTypes.ClipPush, Identity.DeviceId, body);
            _queue.Enqueue(device.DeviceId, envelope);
            if (_connections.TryGetValue(device.DeviceId, out var connection))
                await connection.SendAsync(envelope).ConfigureAwait(false);
        }
    }

    private async Task<PairedDevice?> AuthenticateAsync(HttpContext context)
    {
        var cert = await context.Connection.GetClientCertificateAsync().ConfigureAwait(false);
        return cert is null ? null : Devices.FindByFingerprint(Fingerprints.Of(cert));
    }

    private PairedDevice DeviceOf(IMessageContext ctx) =>
        ctx is DeviceConnection connection ? connection.Device
        : Devices.FindById(ctx.DeviceId) ?? throw new InvalidOperationException("Unknown device.");

    private void DropUnpairedConnections()
    {
        foreach (var (id, connection) in _connections)
        {
            if (Devices.FindById(id) is null && _connections.TryRemove(id, out _))
                _ = connection.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unpaired");
        }
    }

    private static void EnsureHttpUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only http and https URLs can be opened.");
    }

    private static string SanitizeName(string name)
    {
        var trimmed = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (trimmed.Length == 0) trimmed = "Device";
        return trimmed.Length > 64 ? trimmed[..64] : trimmed;
    }

    internal static long? ParseContentRangeStart(string header)
    {
        // "bytes 1000-1999/5000" or "bytes 1000-*/5000"
        var match = ContentRangePattern().Match(header);
        return match.Success ? long.Parse(match.Groups[1].Value) : null;
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = code, message }, ProtocolJson.Options, statusCode: status);

    [GeneratedRegex(@"^[0-9A-HJKMNP-TV-Z]{26}$")]
    private static partial Regex UlidPattern();

    [GeneratedRegex(@"^bytes\s+(\d+)-")]
    private static partial Regex ContentRangePattern();

    public async ValueTask DisposeAsync()
    {
        Devices.Changed -= DropUnpairedConnections;
        _mdns?.Dispose();
        foreach (var connection in _connections.Values)
            await connection.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "server stopping").ConfigureAwait(false);
        _connections.Clear();
        if (_app is not null)
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
