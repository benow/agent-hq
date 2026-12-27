using System.Collections.Concurrent;
using System.Text.Json;
using AgentHQ.Core.Events;

namespace AgentHQ.Api.Services;

/// <summary>Fan-out for live SSE subscribers. Replay comes from the events table.</summary>
public sealed class SseHub
{
    private readonly ConcurrentDictionary<Guid, Func<AgentHqEvent, Task>> _subscribers = new();
    private readonly Serilog.ILogger _log;

    public SseHub(Serilog.ILogger? logger = null) =>
        _log = (logger ?? Serilog.Log.ForContext<SseHub>()).ForContext("Subsystem", "events");

    public IDisposable Subscribe(Func<AgentHqEvent, Task> onEvent)
    {
        var id = Guid.NewGuid();
        _subscribers[id] = onEvent;
        return new Unsubscriber(() => _subscribers.TryRemove(id, out _));
    }

    public Task PublishAsync(AgentHqEvent evt)
    {
        // Each subscriber is an HTTP stream write. A client that disconnected between the
        // event append and this write cancels its write with OperationCanceledException;
        // that subscriber is going away (its handler disposes the subscription as the
        // request unwinds). One dead client must never fail the append for the hub or the
        // other subscribers — that previously surfaced as a hub-wide enqueue failure under
        // load (WorkerTests SSE reconnect race).
        var tasks = _subscribers.Values.Select(f => PublishOneAsync(f, evt));
        return Task.WhenAll(tasks);
    }

    private async Task PublishOneAsync(Func<AgentHqEvent, Task> handler, AgentHqEvent evt)
    {
        try
        {
            await handler(evt);
        }
        catch (OperationCanceledException)
        {
            _log.Debug("SSE subscriber cancelled while writing seq={Seq} type={Type}; delivery dropped for this disconnected client",
                evt.Seq, evt.Type);
        }
    }

    public static string Format(AgentHqEvent evt) =>
        $"id: {evt.Seq}\nevent: {evt.Type}\ndata: {JsonSerializer.Serialize(evt.Payload, AgentHqEvent.JsonOpts)}\n\n";

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
