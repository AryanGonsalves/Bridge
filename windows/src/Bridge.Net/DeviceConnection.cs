using System.Net.WebSockets;
using System.Text;
using Bridge.Core.Devices;
using Bridge.Core.Protocol;
using Bridge.Core.Routing;

namespace Bridge.Net;

/// <summary>One live WebSocket to a paired device. Sends are serialized; receives run on one loop.</summary>
public sealed class DeviceConnection : IMessageContext, IAsyncDisposable
{
    private const int MaxFrameBytes = 16 * 1024 * 1024;

    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public PairedDevice Device { get; }
    public string DeviceId => Device.DeviceId;
    public HelloBody? Hello { get; internal set; }

    public DeviceConnection(PairedDevice device, WebSocket socket)
    {
        Device = device;
        _socket = socket;
    }

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public async Task SendAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(envelope.Serialize());
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsOpen) return;
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Reads one full text frame. Returns null when the socket closes.</summary>
    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Text)
                throw new ProtocolException("Only text frames are allowed on the control channel.");

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxFrameBytes)
                throw new ProtocolException("Frame too large.");
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                // Do not wait forever for a peer that will never answer the close handshake.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(status, reason, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Peer already gone or the socket is being torn down by the request ending.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(WebSocketCloseStatus.NormalClosure, "bye").ConfigureAwait(false);
        _socket.Dispose();
        _sendLock.Dispose();
    }
}
