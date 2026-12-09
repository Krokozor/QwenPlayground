using Xunit;
using System.Text;
using System.Text.Json;
using Remote.Module.Protocol;

namespace Remote.Module.Tests;

/// <summary>
/// QcpStreamIO framing over plain streams: round-trips, EOF semantics and the M1 guards
/// (oversized frame cap, no negative-length allocation).
/// </summary>
public class QcpStreamIOTests
{
    [Fact]
    public async Task JsonFrameRoundTrip()
    {
        using var ms = new MemoryStream();
        var io = new QcpStreamIO(ms, ms);

        var env = new QcpEnvelope
        {
            Id = "1",
            Type = "request",
            Name = "shell",
            Chat = "chat-1",
            Payload = JsonSerializer.SerializeToElement(new { command = "dir" }),
        };
        await io.WriteJsonAsync(env);

        ms.Seek(0, SeekOrigin.Begin);
        var (kind, payload) = await io.ReadFrameAsync();
        Assert.Equal(QcpStreamIO.KindJson, kind);

        var back = QcpEnvelope.FromJson(Encoding.UTF8.GetString(payload));
        Assert.Equal("1", back.Id);
        Assert.Equal("request", back.Type);
        Assert.Equal("shell", back.Name);
        Assert.Equal("chat-1", back.Chat);
        Assert.Equal("dir", back.Payload.GetProperty("command").GetString());
    }

    [Fact]
    public async Task BinFrameRoundTrip()
    {
        using var ms = new MemoryStream();
        var io = new QcpStreamIO(ms, ms);

        byte[] raw = [9, 8, 7, 6, 5, 4, 3, 2, 1, 0];
        await io.WriteBinAsync(1, "bin-42", raw);

        ms.Seek(0, SeekOrigin.Begin);
        var (kind, payload) = await io.ReadFrameAsync();
        Assert.Equal(QcpStreamIO.KindBin, kind);
        Assert.Equal(1, payload[0]);
        Assert.Equal(6, payload[1] | (payload[2] << 8));
        Assert.Equal("bin-42", Encoding.UTF8.GetString(payload, 3, 6));
        Assert.Equal(raw, payload[9..]);
    }

    [Fact]
    public async Task EmptyStreamThrowsEndOfStream()
    {
        using var ms = new MemoryStream();
        var io = new QcpStreamIO(ms, ms);
        await Assert.ThrowsAsync<EndOfStreamException>(() => io.ReadFrameAsync());
    }

    [Fact]
    public async Task PartialPayloadThrowsEndOfStream()
    {
        using var ms = new MemoryStream();
        // Header promises 100 payload bytes, only 10 follow.
        var header = new byte[5];
        header[0] = 100;
        header[4] = QcpStreamIO.KindJson;
        ms.Write(header);
        ms.Write(new byte[10]);

        var io = new QcpStreamIO(ms, ms);
        await Assert.ThrowsAsync<EndOfStreamException>(() => io.ReadFrameAsync());
    }

    [Fact]
    public async Task OversizedFrameThrowsInvalidData()
    {
        // Bug M1: the length used to be summed with a signed shift (negative for high bits) and
        // there was no cap — a hostile/buggy peer could force a huge allocation or an
        // OverflowException. Now: cap check BEFORE allocation, unsigned arithmetic.
        using var ms = new MemoryStream();
        var header = new byte[5];
        uint tooBig = (uint)QcpStreamIO.MaxFrameBytes + 1;
        header[0] = (byte)(tooBig & 0xFF);
        header[1] = (byte)((tooBig >> 8) & 0xFF);
        header[2] = (byte)((tooBig >> 16) & 0xFF);
        header[3] = (byte)((tooBig >> 24) & 0xFF); // high bit set — the old signed sum went negative
        header[4] = QcpStreamIO.KindJson;
        ms.Write(header);
        ms.Seek(0, SeekOrigin.Begin); // the reader starts at position 0

        var io = new QcpStreamIO(ms, ms);
        await Assert.ThrowsAsync<InvalidDataException>(() => io.ReadFrameAsync());
    }

    [Fact]
    public async Task HighBitLengthWithoutCapWouldHaveOverflowed()
    {
        // Sanity for the M1 fix: 0x80000000 used to become int.MinValue → new byte[negative].
        // With the cap it is refused as oversized (and never allocated).
        using var ms = new MemoryStream();
        var header = new byte[] { 0, 0, 0, 0x80, QcpStreamIO.KindJson };
        ms.Write(header);
        ms.Seek(0, SeekOrigin.Begin);

        var io = new QcpStreamIO(ms, ms);
        await Assert.ThrowsAsync<InvalidDataException>(() => io.ReadFrameAsync());
    }

    // ── TryWriteJsonAsync (bughunt iter-3 M1): refuse oversized responses ─────────────

    [Fact]
    public async Task TryWriteJsonRefusesOversizedPayload()
    {
        // A response whose JSON frame would exceed the cap must be refused (returns false,
        // writes NOTHING) instead of putting an oversized frame on the wire — the harness
        // would reject it ("Frame too large") and kill the connection.
        using var ms = new MemoryStream();
        var io = new QcpStreamIO(Stream.Null, ms); // output = ms (write-only test)
        var env = QcpEnvelope.Response("req-1", "read_file", new string('z', 5000));
        bool written = await io.TryWriteJsonAsync(env, maxPayloadBytes: 100);
        Assert.False(written);
        Assert.Equal(0, ms.Length); // nothing written
    }

    [Fact]
    public async Task TryWriteJsonWritesWhenItFits()
    {
        using var ms = new MemoryStream();
        var io = new QcpStreamIO(Stream.Null, ms); // output = ms (write-only test)
        var env = QcpEnvelope.Response("req-1", "ping", "hi");
        bool written = await io.TryWriteJsonAsync(env, maxPayloadBytes: 1024);
        Assert.True(written);
        Assert.True(ms.Length > 0);
    }
}
