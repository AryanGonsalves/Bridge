using Bridge.Core.Protocol;

namespace Bridge.Core.Sync;

/// <summary>
/// Per-device queue of envelopes that need an acknowledgement (clipboard pushes). Items stay until the
/// device acks them, so a phone that was asleep receives the latest clipboard when it reconnects.
/// Only the newest clipboard item matters, so a new clip.push replaces older unacked ones.
/// </summary>
public sealed class OutboundQueue
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Envelope>> _pending = new(StringComparer.Ordinal);
    private readonly int _maxPerDevice;

    public OutboundQueue(int maxPerDevice = 20) => _maxPerDevice = maxPerDevice;

    public void Enqueue(string deviceId, Envelope envelope)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(deviceId, out var list))
                _pending[deviceId] = list = [];

            if (envelope.Type == MessageTypes.ClipPush)
                list.RemoveAll(e => e.Type == MessageTypes.ClipPush);

            list.Add(envelope);
            if (list.Count > _maxPerDevice)
                list.RemoveRange(0, list.Count - _maxPerDevice);
        }
    }

    public IReadOnlyList<Envelope> Pending(string deviceId)
    {
        lock (_gate)
            return _pending.TryGetValue(deviceId, out var list) ? list.ToList() : [];
    }

    public bool Ack(string deviceId, string envelopeId)
    {
        lock (_gate)
            return _pending.TryGetValue(deviceId, out var list) && list.RemoveAll(e => e.Id == envelopeId) > 0;
    }

    public int Count(string deviceId)
    {
        lock (_gate)
            return _pending.TryGetValue(deviceId, out var list) ? list.Count : 0;
    }
}
