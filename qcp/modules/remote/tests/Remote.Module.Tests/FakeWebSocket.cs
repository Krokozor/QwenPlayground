using System.Net.WebSockets;

namespace Remote.Module.Tests;

/// <summary>
/// In-memory WebSocket for unit tests: a queue of messages to receive and a log of what was
/// sent. Implements the .NET 10 abstract surface of WebSocket (the byte[]/Memory overloads
/// WsStream calls are non-abstract shims that delegate to these).
/// </summary>
internal sealed class FakeWebSocket : WebSocket
{
    private readonly Queue<(byte[] Data, WebSocketMessageType Type, bool EndOfMessage)> _inbox = new();
    private readonly object _gate = new();

    /// <summary>Binary messages sent via SendAsync (one entry per Flush).</summary>
    public List<byte[]> Sent { get; } = new();

    public void EnqueueMessage(byte[] data, bool endOfMessage = true)
    {
        lock (_gate) _inbox.Enqueue((data, WebSocketMessageType.Binary, endOfMessage));
    }

    /// <summary>Enqueue one fragment of a fragmented message (EndOfMessage=false).</summary>
    public void EnqueueFragment(byte[] data)
    {
        lock (_gate) _inbox.Enqueue((data, WebSocketMessageType.Binary, false));
    }

    /// <summary>Enqueue a Close frame — the next receive reports EOF.</summary>
    public void EnqueueClose()
    {
        lock (_gate) _inbox.Enqueue((Array.Empty<byte>(), WebSocketMessageType.Close, true));
    }

    // ── Abstract surface (.NET 10) ────────────────────────────────────────────────────

    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;

    public override void Abort() { /* nothing to abort */ }
    public override void Dispose() { /* nothing to release */ }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? closeStatusDescription, CancellationToken cancellationToken)
        => Task.CompletedTask; // never called in these tests

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? closeStatusDescription, CancellationToken cancellationToken)
        => Task.CompletedTask; // never called in these tests

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_inbox.Count == 0)
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var (data, type, eom) = _inbox.Dequeue();
            int n = Math.Min(data.Length, buffer.Count);
            data.AsSpan(0, n).CopyTo(buffer.Array!.AsSpan(buffer.Offset, n));
            return Task.FromResult(new WebSocketReceiveResult(n, type, eom));
        }
    }

    public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_inbox.Count == 0)
                return new ValueTask<ValueWebSocketReceiveResult>(new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var (data, type, eom) = _inbox.Dequeue();
            int n = Math.Min(data.Length, buffer.Length);
            data.AsSpan(0, n).CopyTo(buffer.Span);
            return new ValueTask<ValueWebSocketReceiveResult>(new ValueWebSocketReceiveResult(n, type, eom));
        }
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        lock (_gate) Sent.Add(buffer.Array![buffer.Offset..(buffer.Offset + buffer.Count)].ToArray());
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        lock (_gate) Sent.Add(buffer.ToArray());
        return default;
    }
}
