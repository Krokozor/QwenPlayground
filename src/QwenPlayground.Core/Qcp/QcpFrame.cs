using System.Buffers.Binary;
using System.Text;
using Qcp.Shared;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Кадры QCP (docs/QCP.md §2.2). Весь поток — length-prefixed кадры (не NDJSON):
/// <code>[4-byte LE length][1-byte kind][payload]</code>
/// <list type="bullet">
/// <item><c>kind=0x01</c> JSON — payload = UTF-8 JSON-огибающий (envelope).</item>
/// <item><c>kind=0x02</c> BIN — payload = бинарный фрейм: <c>[1-byte mime][2-byte LE id_len][id][raw]</c>.</item>
/// </list>
/// Length — число байт в payload (без 5-байтового заголовка). Кадры — чистая функция
/// (без состояния), поэтому тестируются напрямую на MemoryStream.
///
/// Протокольные константы (kinds, кап кадра, mime-теги) — в <see cref="QcpProtocolLimits"/>:
/// ТОТ ЖЕ файл компилируется в модули (qcp/shared/) — один источник истины на обеих сторонах
/// wire (bughunt iter-2 H1: модуль капал кадры на 128 МБ, харнесс отбивал &gt;64 МБ).
/// </summary>
public static class QcpFrame
{
    /// <summary>Kind JSON-кадра (envelope) — алиас общего протокольного константа.</summary>
    public const byte KindJson = QcpProtocolLimits.KindJson;

    /// <summary>Kind бинарного кадра — алиас общего протокольного константа.</summary>
    public const byte KindBin = QcpProtocolLimits.KindBin;

    /// <summary>Размер заголовка кадра: 4 (length) + 1 (kind).</summary>
    public const int HeaderSize = QcpProtocolLimits.HeaderSize;

    /// <summary>
    /// Верхняя граница payload одного кадра (защита от абсурдной длины от модуля). Общий
    /// протокольный констант — у модулей та же граница (QcpProtocolLimits.MaxFramePayloadBytes).
    /// </summary>
    public const int MaxPayloadBytes = QcpProtocolLimits.MaxFramePayloadBytes;

    // ── MIME-теги (docs/QCP.md §4.1) — алиасы общего протокольного набора ──
    public const int MimePng = QcpProtocolLimits.MimePng;
    public const int MimeGlb = QcpProtocolLimits.MimeGlb;
    public const int MimeObj = QcpProtocolLimits.MimeObj;
    public const int MimeStl = QcpProtocolLimits.MimeStl;
    public const int MimeTxt = QcpProtocolLimits.MimeTxt;
    public const int MimeUnknown = QcpProtocolLimits.MimeUnknown;

    /// <summary>Расширение файла для MIME-тега (артефакты tool-ответов и event-бинарей).</summary>
    public static string ExtensionFor(int mimeTag) => mimeTag switch
    {
        MimePng => "png",
        MimeGlb => "glb",
        MimeObj => "obj",
        MimeStl => "stl",
        MimeTxt => "txt",
        _ => "bin"
    };

    /// <summary>Один прочитанный кадр: либо JSON (envelope), либо BIN (binary frame).</summary>
    public sealed class Frame
    {
        public byte Kind { get; init; }
        public QcpEnvelope? Envelope { get; init; }
        public QcpBinaryFrame? Bin { get; init; }
    }

    // ── Запись ──

    /// <summary>Пишет JSON-кадр (envelope) в поток.</summary>
    public static void WriteJson(Stream stream, QcpEnvelope envelope)
    {
        var payload = Encoding.UTF8.GetBytes(envelope.ToJson());
        WriteHeader(stream, payload.Length, KindJson);
        stream.Write(payload, 0, payload.Length);
    }

    /// <summary>Пишет BIN-кадр (бинарный фрейм) в поток.</summary>
    public static void WriteBin(Stream stream, string id, int mimeTag, byte[] data)
    {
        var idBytes = Encoding.UTF8.GetBytes(id);
        // payload: [1-byte mime][2-byte LE id_len][id][raw]
        var payload = new byte[1 + 2 + idBytes.Length + data.Length];
        var offset = 0;
        payload[offset++] = (byte)mimeTag;
        BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(offset, 2), (short)idBytes.Length);
        offset += 2;
        idBytes.CopyTo(payload, offset);
        offset += idBytes.Length;
        data.CopyTo(payload, offset);
        WriteHeader(stream, payload.Length, KindBin);
        stream.Write(payload, 0, payload.Length);
    }

    private static void WriteHeader(Stream stream, int length, byte kind)
    {
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        header[4] = kind;
        stream.Write(header, 0, header.Length);
    }

    // ── Чтение ──

    /// <summary>
    /// Читает один кадр из потока. Возвращает null при чистом EOF (поток закрыт).
    /// Бросает <see cref="QcpProtocolException"/> на неполном кадре / неизвестном kind.
    /// </summary>
    public static async Task<Frame?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[HeaderSize];
        if (!await ReadExactlyAsync(stream, header, 0, HeaderSize, ct))
            return null; // EOF

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        byte kind = header[4];
        if (length < 0)
            throw new QcpProtocolException($"Invalid frame length: {length}");
        if (length > MaxPayloadBytes)
            throw new QcpProtocolException($"Frame too large: {length} bytes (max {MaxPayloadBytes})");

        var payload = new byte[length];
        if (length > 0 && !await ReadExactlyAsync(stream, payload, 0, length, ct))
            throw new QcpProtocolException($"Stream closed mid-frame (expected {length} payload bytes)");

        return kind switch
        {
            KindJson => new Frame { Kind = kind, Envelope = QcpEnvelope.Parse(Encoding.UTF8.GetString(payload)) },
            KindBin => new Frame { Kind = kind, Bin = ParseBin(payload) },
            _ => throw new QcpProtocolException($"Unknown frame kind: 0x{kind:X2}")
        };
    }

    /// <summary>
    /// Синхронная версия (для тестов на MemoryStream). Semantics как <see cref="ReadFrameAsync"/>.
    /// </summary>
    public static Frame? ReadFrame(Stream stream)
    {
        var header = new byte[HeaderSize];
        if (!ReadExactly(stream, header, 0, HeaderSize))
            return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        byte kind = header[4];
        if (length < 0)
            throw new QcpProtocolException($"Invalid frame length: {length}");
        if (length > MaxPayloadBytes)
            throw new QcpProtocolException($"Frame too large: {length} bytes (max {MaxPayloadBytes})");
        var payload = new byte[length];
        if (length > 0 && !ReadExactly(stream, payload, 0, length))
            throw new QcpProtocolException($"Stream closed mid-frame (expected {length} payload bytes)");
        return kind switch
        {
            KindJson => new Frame { Kind = kind, Envelope = QcpEnvelope.Parse(Encoding.UTF8.GetString(payload)) },
            KindBin => new Frame { Kind = kind, Bin = ParseBin(payload) },
            _ => throw new QcpProtocolException($"Unknown frame kind: 0x{kind:X2}")
        };
    }

    /// <summary>Разбирает payload BIN-кадра: <c>[1-byte mime][2-byte LE id_len][id][raw]</c>.</summary>
    public static QcpBinaryFrame ParseBin(byte[] payload)
    {
        if (payload.Length < 3)
            throw new QcpProtocolException($"BIN frame too short: {payload.Length} bytes");
        int mime = payload[0];
        int idLen = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(1, 2));
        if (idLen < 0)
            throw new QcpProtocolException($"BIN frame id_len is negative: {idLen}");
        if (payload.Length < 3 + idLen)
            throw new QcpProtocolException($"BIN frame id_len {idLen} exceeds payload {payload.Length}");
        var id = Encoding.UTF8.GetString(payload, 3, idLen);
        var data = payload.AsSpan(3 + idLen).ToArray();
        return new QcpBinaryFrame { Id = id, MimeTag = mime, Data = data };
    }

    // ── Вспомогательные чтения ──

    // EOF (n==0) — любой: чистый (read==0) или mid-frame (read>0, процесс умер на середине
    // записи). В обоих случаях соединение закрывается — возвращаем false, ReadFrame → null.
    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), ct);
            if (n == 0)
                return false;
            read += n;
        }
        return true;
    }

    private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buffer, offset + read, count - read);
            if (n == 0)
                return false;
            read += n;
        }
        return true;
    }
}

/// <summary>Ошибка протокола QCP (неполный кадр, неизвестный kind, повреждённый payload).</summary>
public sealed class QcpProtocolException : Exception
{
    public QcpProtocolException(string message) : base(message) { }
}
