using Bridge.Core.Protocol;

namespace Bridge.Core.Routing;

/// <summary>Context for one inbound message: who sent it and how to reply on the same connection.</summary>
public interface IMessageContext
{
    string DeviceId { get; }
    Task SendAsync(Envelope envelope, CancellationToken cancellationToken = default);
}

/// <summary>Dispatches envelopes to handlers by type. Unknown types are logged and ignored (protocol rule).</summary>
public sealed class MessageRouter
{
    private readonly Dictionary<string, Func<Envelope, IMessageContext, CancellationToken, Task>> _handlers =
        new(StringComparer.Ordinal);

    public event Action<Envelope>? UnknownMessage;

    public MessageRouter On(string type, Func<Envelope, IMessageContext, CancellationToken, Task> handler)
    {
        _handlers[type] = handler;
        return this;
    }

    public MessageRouter On<TBody>(string type, Func<Envelope, TBody, IMessageContext, CancellationToken, Task> handler) =>
        On(type, (env, ctx, ct) => handler(env, env.GetBody<TBody>(), ctx, ct));

    public async Task<bool> DispatchAsync(Envelope envelope, IMessageContext context, CancellationToken cancellationToken = default)
    {
        if (!_handlers.TryGetValue(envelope.Type, out var handler))
        {
            UnknownMessage?.Invoke(envelope);
            return false;
        }
        await handler(envelope, context, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
