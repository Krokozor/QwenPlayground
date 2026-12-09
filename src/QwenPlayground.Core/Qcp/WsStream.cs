using System.Net.WebSockets;
using Qcp.Shared;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Presents a <see cref="WebSocket"/> as a byte <see cref="Stream"/> so the existing QCP
/// framing layer (QcpFrame) works over WebSocket unchanged (R6b — the Cloudflare-tunnel path).
///
/// Write model: bytes are buffered; <see cref="Flush"/>/<see cref="FlushAsync"/> send the
/// buffer as ONE binary WebSocket message. QcpClient.WriteFrameAsync flushes after every
/// frame, so one WS message == one QCP frame. The length-prefix inside the frame is
/// redundant over WS (messages have boundaries) but harmless — QcpFrame stays untouched.
///
/// Read model: received messages are presented as a continuous byte stream. A message is
/// accumulated across ReceiveAsync calls (fragmented messages are supported), then handed
/// out byte-by-byte; a partial read keeps the remainder buffered for the next call. The
/// reader is single-threaded (one read loop), so no read-side locking is needed.
///
/// Send/Receive may run concurrently (ClientWebSocket allows one of each at a time); writes
/// are serialized by QcpClient's write lock, so there is never two concurrent sends.
/// </summary>
public sealed class WsStream : Stream
{
    private readonly WebSocket _ws;

    // ── Write side (buffered; flushed as one message) ──
    private readonly object _writeLock = new();
    private MemoryStream _writeBuf = new();

    // ── Read side (single reader; buffered current message) ──
    private byte[] _readBuf = Array.Empty<byte>();
    private int _readPos;
    private int _readLen;
    private bool _readEof;

    // Hard cap on ONE incoming WS message (bughunt iter-3 M3): the framing layer caps
    // individual frames, but only AFTER this stream has buffered the whole message — an
    // unbounded buffer would let a hostile peer exhaust memory. Mirrors the module's copy
    // (qcp/modules/remote/src/Remote.Module/Protocol/WsStream.cs) — keep them in sync (L3).
    private readonly int _maxMessageBytes;

    public WsStream(WebSocket ws)
        : this(ws, QcpProtocolLimits.MaxFramePayloadBytes + QcpProtocolLimits.HeaderSize)
    {
    }

    /// <summary>Test seam: custom maximum message size (production uses the shared frame cap + header).</summary>
    internal WsStream(WebSocket ws, int maxMessageBytes)
    {
        _ws = ws;
        _maxMessageBytes = maxMessageBytes;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
        byte[]? data = TakeWriteBuffer();
        if (data is null) return;
        _ws.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None)
           .GetAwaiter().GetResult();
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        byte[]? data = TakeWriteBuffer();
        if (data is null) return Task.CompletedTask;
        return _ws.SendAsync(data, WebSocketMessageType.Binary, true, cancellationToken);
    }

    /// <summary>Detach the buffered write bytes (copy + clear) under the write lock; null if empty.</summary>
    private byte[]? TakeWriteBuffer()
    {
        lock (_writeLock)
        {
            if (_writeBuf.Length == 0) return null;
            byte[] data = _writeBuf.ToArray();
            _writeBuf.SetLength(0);
            return data;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_writeLock) _writeBuf.Write(buffer, offset, count);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        // Buffering is a fast in-memory copy; the actual send happens on Flush.
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        lock (_writeLock) _writeBuf.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    // ── Read side ──

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Hand out bytes from the currently buffered message first.
        if (_readPos < _readLen)
            return CopyFromBuffer(buffer);

        if (_readEof) return 0;

        // Accumulate the next WS message (handles fragmentation), then buffer it.
        // Empty messages are SKIPPED, not treated as EOF (module-side bug B2, backported
        // here — bughunt iter-2 L3): a 0-byte message would make QcpFrame.ReadExactly see
        // n==0 and kill the connection as if the peer closed. Only a Close frame means EOF.
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                // 64 KB receive chunks; large frames (screenshots) accumulate across calls.
                byte[] chunk = new byte[64 * 1024];
                result = await _ws.ReceiveAsync(chunk, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _readEof = true;
                    return 0; // peer closed
                }
                ms.Write(chunk, 0, result.Count);
                // Message size cap (bughunt iter-3 M3): checked per chunk so a huge message is
                // refused EARLY instead of being fully buffered. The framing layer's own cap
                // only applies after this stream has handed out the bytes — too late for the
                // memory that was already allocated.
                if (ms.Length > _maxMessageBytes)
                    throw new InvalidDataException(
                        $"WS message too large: exceeds {_maxMessageBytes} bytes (max legitimate QCP frame).");
            }
            while (!result.EndOfMessage);

            _readBuf = ms.ToArray();
            _readPos = 0;
            _readLen = _readBuf.Length;
            if (_readLen > 0)
                return CopyFromBuffer(buffer);
            // Empty message — loop and wait for the next one.
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        // Not used on the production path (QCP reads are async); provided for completeness.
        return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    }

    private int CopyFromBuffer(Memory<byte> buffer)
    {
        int available = _readLen - _readPos;
        int toCopy = Math.Min(available, buffer.Length);
        _readBuf.AsSpan(_readPos, toCopy).CopyTo(buffer.Span);
        _readPos += toCopy;
        return toCopy;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _ws.Dispose(); } catch { /* best effort */ }
        }
        base.Dispose(disposing);
    }
}