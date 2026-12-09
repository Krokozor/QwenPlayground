using Xunit;
using System.Text;
using System.Text.Json;
using Remote.Module.Protocol;

namespace Remote.Module.Tests;

/// <summary>
/// WsStream + QcpStreamIO over a fake WebSocket: the bugs this locks down are B2 (an empty WS
/// message must NOT be read as EOF) and the general frame round-trip over the WS transport.
/// </summary>
public class WsStreamTests
{
    private static byte[] MakeFrame(string json, byte kind = QcpStreamIO.KindJson)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[5 + payload.Length];
        frame[0] = (byte)(payload.Length & 0xFF);
        frame[1] = (byte)((payload.Length >> 8) & 0xFF);
        frame[2] = (byte)((payload.Length >> 16) & 0xFF);
        frame[3] = (byte)((payload.Length >> 24) & 0xFF);
        frame[4] = kind;
        payload.CopyTo(frame, 5);
        return frame;
    }

    [Fact]
    public async Task EmptyMessageIsNotEof()
    {
        // Bug B2: an empty binary message used to surface as ReadAsync()==0, which
        // QcpStreamIO.ReadExactAsync reads as EOF and kills the connection.
        var ws = new FakeWebSocket();
        ws.EnqueueMessage(Array.Empty<byte>());          // empty message — skip, not EOF
        ws.EnqueueMessage(MakeFrame("{\"id\":\"1\",\"type\":\"state\",\"payload\":{\"line\":\"x\"}}"));

        using var stream = new WsStream(ws);
        var io = new QcpStreamIO(stream, Stream.Null);

        var (kind, payload) = await io.ReadFrameAsync();
        Assert.Equal(QcpStreamIO.KindJson, kind);
        Assert.Contains("\"type\":\"state\"", Encoding.UTF8.GetString(payload));
    }

    [Fact]
    public async Task FragmentedMessageIsReassembled()
    {
        var frame = MakeFrame("{\"id\":\"2\",\"type\":\"state\",\"payload\":{\"line\":\"frag\"}}");
        var ws = new FakeWebSocket();
        ws.EnqueueFragment(frame[..10]);      // first fragment — message continues
        ws.EnqueueMessage(frame[10..]);       // final fragment — ends the message

        using var stream = new WsStream(ws);
        var io = new QcpStreamIO(stream, Stream.Null);

        var (kind, payload) = await io.ReadFrameAsync();
        Assert.Equal(QcpStreamIO.KindJson, kind);
        Assert.Equal(frame.Skip(5).ToArray(), payload);
    }

    [Fact]
    public async Task CloseFrameMeansEof()
    {
        var ws = new FakeWebSocket();
        ws.EnqueueClose();

        using var stream = new WsStream(ws);
        var io = new QcpStreamIO(stream, Stream.Null);

        await Assert.ThrowsAsync<EndOfStreamException>(() => io.ReadFrameAsync());
    }

    [Fact]
    public async Task WriteSideSendsOneMessagePerFlush()
    {
        var ws = new FakeWebSocket();
        using var stream = new WsStream(ws);
        var io = new QcpStreamIO(stream, stream);

        var env = new QcpEnvelope
        {
            Id = "resp-1",
            Type = "response",
            Ref = "req-1",
            Name = "ping",
            Payload = JsonSerializer.SerializeToElement(new { text = "hi" }),
        };
        await io.WriteJsonAsync(env);

        var sent = Assert.Single(ws.Sent);
        var (kind, payload) = ParseFrame(sent);
        Assert.Equal(QcpStreamIO.KindJson, kind);
        var json = Encoding.UTF8.GetString(payload);
        Assert.Contains("\"type\":\"response\"", json);
        Assert.Contains("\"ref\":\"req-1\"", json);
    }

    [Fact]
    public async Task BinFrameRoundTripOverWs()
    {
        var ws = new FakeWebSocket();
        using var stream = new WsStream(ws);
        var io = new QcpStreamIO(stream, stream);

        byte[] raw = [1, 2, 3, 4, 5];
        await io.WriteBinAsync(1, "bin-9", raw);

        var sent = Assert.Single(ws.Sent);
        var (kind, payload) = ParseFrame(sent);
        Assert.Equal(QcpStreamIO.KindBin, kind);
        Assert.Equal(1, payload[0]);                       // mime
        Assert.Equal(5, payload[1] | (payload[2] << 8));   // id_len
        Assert.Equal("bin-9", Encoding.UTF8.GetString(payload, 3, 5));
        Assert.Equal(raw, payload[8..]);
    }

    // ── Message size cap (bughunt iter-3 M3) ──────────────────────────────────────────

    [Fact]
    public async Task OversizedMessageIsRefused()
    {
        // A WS message larger than the max legitimate QCP frame must be refused EARLY (per
        // chunk), not fully buffered — an unbounded buffer would let a hostile peer (via the
        // tunnel, before auth) exhaust memory before the framing layer's cap ever applies.
        var ws = new FakeWebSocket();
        ws.EnqueueMessage(new byte[200]); // 200-byte message

        using var stream = new WsStream(ws, maxMessageBytes: 100); // test seam: tiny cap
        await Assert.ThrowsAsync<InvalidDataException>(
            () => stream.ReadAsync(new byte[64 * 1024]).AsTask());
    }

    [Fact]
    public async Task MessageAtTheCapIsAccepted()
    {
        var ws = new FakeWebSocket();
        ws.EnqueueMessage(new byte[100]);

        using var stream = new WsStream(ws, maxMessageBytes: 100);
        int read = await stream.ReadAsync(new byte[64 * 1024]).AsTask();
        Assert.Equal(100, read);
    }

    private static (byte Kind, byte[] Payload) ParseFrame(byte[] frame)
    {
        int length = frame[0] | (frame[1] << 8) | (frame[2] << 16) | (frame[3] << 24);
        Assert.Equal(frame.Length - 5, length);
        return (frame[4], frame[5..]);
    }
}
