using System.Text;
using Qcp.Shared;

namespace Remote.Module.Protocol;

/// <summary>
/// QCP framing over a stream (qcp/docs/QCP-MODULE.md §2). Length-prefixed frames:
/// <c>[4-byte LE length][1-byte kind][payload]</c>. kind 0x01 = JSON envelope,
/// 0x02 = BIN frame. The stream carries ONLY frames; every write is flushed (a pipe is
/// block-buffered, so an unflushed frame is never seen by the harness).
///
/// Adapted from the Sandbox3D module's protocol layer (qcp/modules/sandbox3d). For the
/// remote module the stream is a TCP socket (full-duplex: the same stream for read and write).
///
/// Protocol constants (kinds, frame cap) live in <see cref="QcpProtocolLimits"/> — the SAME
/// file is compiled into the harness, so the two sides can never disagree (bughunt H1).
/// </summary>
public sealed class QcpStreamIO
{
    /// <summary>JSON envelope frame kind (alias of the shared protocol constant).</summary>
    public const byte KindJson = QcpProtocolLimits.KindJson;

    /// <summary>BIN frame kind (alias of the shared protocol constant).</summary>
    public const byte KindBin = QcpProtocolLimits.KindBin;

    private readonly Stream _input;
    private readonly Stream _output;

    // Serializes frame writes: handlers may fire response+state concurrently, and an
    // interleaved header/payload would corrupt the stream (harness read loop NRE).
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public QcpStreamIO(Stream input, Stream output)
    {
        _input = input;
        _output = output;
    }

    /// <summary>Writes a JSON envelope frame (kind 0x01).</summary>
    public async Task WriteJsonAsync(QcpEnvelope env)
    {
        var payload = Encoding.UTF8.GetBytes(env.ToJson());
        await WriteFrameAsync(KindJson, payload);
    }

    /// <summary>
    /// Writes a JSON envelope frame, REFUSING payloads that would exceed
    /// <paramref name="maxPayloadBytes"/> (returns false WITHOUT writing). The harness rejects
    /// oversized frames as protocol errors and kills the connection — a graceful refusal keeps
    /// it alive (bughunt iter-3 M1 family: caller-controlled size params or pathological JSON
    /// escaping could push a response over the shared frame cap).
    /// </summary>
    public async Task<bool> TryWriteJsonAsync(QcpEnvelope env, int maxPayloadBytes)
    {
        var payload = Encoding.UTF8.GetBytes(env.ToJson());
        if (payload.Length > maxPayloadBytes)
            return false;
        await WriteFrameAsync(KindJson, payload);
        return true;
    }

    /// <summary>
    /// Writes a BIN frame (kind 0x02): <c>[1-byte mime][2-byte LE id_len][id][raw]</c>.
    /// The harness binds BIN frames to the envelope by <paramref name="id"/> (order on the
    /// stream does not matter).
    /// </summary>
    public async Task WriteBinAsync(byte mime, string id, byte[] raw)
    {
        var idBytes = Encoding.UTF8.GetBytes(id);
        var payload = new byte[1 + 2 + idBytes.Length + raw.Length];
        payload[0] = mime;
        payload[1] = (byte)(idBytes.Length & 0xFF);
        payload[2] = (byte)((idBytes.Length >> 8) & 0xFF);
        idBytes.CopyTo(payload, 3);
        raw.CopyTo(payload, 3 + idBytes.Length);
        await WriteFrameAsync(KindBin, payload);
    }

    private async Task WriteFrameAsync(byte kind, byte[] payload)
    {
        var header = new byte[5];
        header[0] = (byte)(payload.Length & 0xFF);
        header[1] = (byte)((payload.Length >> 8) & 0xFF);
        header[2] = (byte)((payload.Length >> 16) & 0xFF);
        header[3] = (byte)((payload.Length >> 24) & 0xFF);
        header[4] = kind;
        await _writeLock.WaitAsync();
        try
        {
            await _output.WriteAsync(header, 0, 5);
            await _output.WriteAsync(payload, 0, payload.Length);
            await _output.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Reads the next frame. Returns (kind, payload). Throws <see cref="EndOfStreamException"/>
    /// on EOF (the harness is going away) or a partial frame (protocol error), and
    /// <see cref="InvalidDataException"/> on an oversized frame (bug M1: the length used to be
    /// summed with a signed shift — a high bit made it negative — and there was no cap at all,
    /// so a buggy/hostile peer could force a huge allocation). The cap itself is the shared
    /// protocol constant (H1: it must equal the harness's cap — see QcpProtocolLimits).
    /// </summary>
    public async Task<(byte Kind, byte[] Payload)> ReadFrameAsync()
    {
        var header = new byte[5];
        int read = await ReadExactAsync(header, 0, 5);
        if (read < 5)
            throw new EndOfStreamException("stream EOF — the harness closed the connection.");
        uint length = (uint)(header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24));
        if (length > MaxFrameBytes)
            throw new InvalidDataException($"frame too large: {length} bytes > {MaxFrameBytes} cap.");
        byte kind = header[4];
        var payload = new byte[length];
        if (length > 0)
        {
            int readPayload = await ReadExactAsync(payload, 0, (int)length);
            if (readPayload < length)
                throw new EndOfStreamException("stream EOF mid-payload — protocol error.");
        }
        return (kind, payload);
    }

    /// <summary>
    /// Hard cap on a single frame payload — the SHARED protocol constant
    /// (<see cref="QcpProtocolLimits.MaxFramePayloadBytes"/>, 64 MB), identical on the
    /// harness side. The largest legitimate payload is a 40 MB file transfer or a
    /// virtual-screen PNG; anything above the cap is a protocol error on BOTH sides.
    /// (History: this used to be a module-private 128 MB, which diverged from the
    /// harness's 64 MB — a screenshot between the caps killed the connection. H1.)
    /// </summary>
    public const int MaxFrameBytes = QcpProtocolLimits.MaxFramePayloadBytes;

    private async Task<int> ReadExactAsync(byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = await _input.ReadAsync(buffer, offset + total, count - total);
            if (n <= 0)
                return total; // EOF
            total += n;
        }
        return total;
    }
}
