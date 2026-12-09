using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Устойчивое чтение полей JSON-огибающего. Модуль — внешний процесс, его payload
/// недоверенный: неверный тип поля не должен бросать исключение и убивать read-loop.
/// </summary>
internal static class QcpJson
{
    public static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool Bool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static int Int(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
}

/// <summary>
/// JSON-огибающий QCP (docs/QCP.md §3). Все JSON-кадры — один формат.
/// </summary>
public sealed class QcpEnvelope
{
    /// <summary>Уникальный id сообщения.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Тип: <c>request</c> (harness→module), <c>response</c> (module→harness),
    /// <c>event</c> (module→harness, инициативный), <c>state</c> (module→harness, ambient),
    /// <c>capabilities</c> (module→harness, при коннекте).
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Для <c>response</c>: id <c>request</c>, на который отвечает.</summary>
    public string? Ref { get; set; }

    /// <summary>GUID чата (harness→module; docs/QCP.md §9).</summary>
    public string? Chat { get; set; }

    /// <summary>Имя tool (request/response) или имя event (event).</summary>
    public string? Name { get; set; }

    /// <summary>JSON-payload (содержимое tool / event / state).</summary>
    public JsonNode? Payload { get; set; }

    /// <summary>Id бинарных фреймов, прикреплённых к сообщению (docs/QCP.md §4).</summary>
    public List<string> BinaryRefs { get; } = new();

    /// <summary>Сериализует envelope в JSON-строку (для JSON-кадра).</summary>
    public string ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["type"] = Type
        };
        if (Ref is not null) obj["ref"] = Ref;
        if (Chat is not null) obj["chat"] = Chat;
        if (Name is not null) obj["name"] = Name;
        if (Payload is not null) obj["payload"] = Payload;
        if (BinaryRefs.Count > 0)
            obj["binary_refs"] = new JsonArray(BinaryRefs.Select(r => (JsonNode)r).ToArray());
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>Разбирает JSON-строку в envelope. Null/мусор/неверные типы — null.</summary>
    public static QcpEnvelope? Parse(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return null;
            var env = new QcpEnvelope
            {
                Id = QcpJson.Str(obj["id"]) ?? string.Empty,
                Type = QcpJson.Str(obj["type"]) ?? string.Empty,
                Ref = QcpJson.Str(obj["ref"]),
                Chat = QcpJson.Str(obj["chat"]),
                Name = QcpJson.Str(obj["name"]),
                Payload = obj["payload"]
            };
            if (obj["binary_refs"] is JsonArray refs)
            {
                foreach (var r in refs)
                {
                    if (QcpJson.Str(r) is { } id)
                        env.BinaryRefs.Add(id);
                }
            }
            return env;
        }
        catch
        {
            // Недоверенный вход: любая ошибка разбора = «не envelope», не исключение.
            return null;
        }
    }
}

/// <summary>
/// Бинарный фрейм QCP (docs/QCP.md §4). Рендеры и другие бинарные наблюдения —
/// не base64-in-JSON, а отдельные BIN-кадры на том же потоке.
/// </summary>
public sealed class QcpBinaryFrame
{
    /// <summary>Короткий id (например <c>bin-1</c>), на который ссылается <c>binary_refs</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>MIME-тег (1=png, 2=glb, 3=obj, 4=stl, 5=txt, 0=unknown).</summary>
    public int MimeTag { get; set; }

    /// <summary>Сырые байты.</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary> MIME-тип по тегу (как харнесс прикрепляет: png → картинка, glb/obj/stl → файл, txt → текст).</summary>
    public string MimeType => MimeTag switch
    {
        1 => "image/png",
        2 => "model/gltf-binary",
        3 => "model/obj",
        4 => "model/stl",
        5 => "text/plain",
        _ => "application/octet-stream"
    };
}

/// <summary>Информация о tool из capabilities (docs/QCP.md §5).</summary>
public sealed class QcpToolInfo
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public JsonNode? Input { get; set; }
}

/// <summary>Информация об event из capabilities (docs/QCP.md §5): wake-политика декларативна.</summary>
public sealed class QcpEventInfo
{
    public string Name { get; set; } = string.Empty;
    /// <summary>Будит ли event агента (declarative; харнесс может переопределить. <c>error</c> — всегда).</summary>
    public bool Wake { get; set; }
    public string Description { get; set; } = string.Empty;
}

/// <summary>Поддержка state management (capability-gated, docs/QCP.md §10).</summary>
public sealed class QcpStateInfo
{
    public bool Branchable { get; set; }
    public bool Snapshots { get; set; }
    public int MaxObjects { get; set; }
}

/// <summary>Shelf-метаданные (docs/QCP.md §8): QCP-модуль = внешний shelf.</summary>
public sealed class QcpShelfInfo
{
    /// <summary>Короткое описание (таблица shelf в промпте).</summary>
    public string Short { get; set; } = string.Empty;
    /// <summary>Длинное описание (для activate_shelf).</summary>
    public string Long { get; set; } = string.Empty;
}

/// <summary>Capabilities модуля (docs/QCP.md §5): первое сообщение при коннекте.</summary>
public sealed class QcpCapabilities
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public List<QcpToolInfo> Tools { get; } = new();
    public List<QcpEventInfo> Events { get; } = new();
    public QcpStateInfo? State { get; set; }
    public QcpShelfInfo? Shelf { get; set; }
}

/// <summary>Результат tool-вызова: envelope + прикреплённые бинарные фреймы (0..N).</summary>
public sealed class QcpResponse
{
    public QcpEnvelope Envelope { get; set; } = new();
    public List<QcpBinaryFrame> Binaries { get; } = new();

    /// <summary>Текстовое содержимое payload (для удобного чтения; бинари отдельно в <see cref="Binaries"/>).</summary>
    public string Text
    {
        get
        {
            var p = Envelope.Payload;
            if (p is null) return string.Empty;
            if (QcpJson.Str(p["text"]) is { } t) return t;
            return p.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
    }
}

/// <summary>Событие модуля (docs/QCP.md §6): инициативное сообщение module→harness.</summary>
public sealed class QcpEvent
{
    public QcpEnvelope Envelope { get; set; } = new();
    public List<QcpBinaryFrame> Binaries { get; } = new();
}
