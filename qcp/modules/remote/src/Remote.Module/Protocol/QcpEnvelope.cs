using System.Text.Json;
using System.Text.Json.Serialization;

namespace Remote.Module.Protocol;

/// <summary>
/// The QCP JSON envelope (qcp/docs/QCP-MODULE.md §3). Every JSON frame carries one envelope.
/// Fields that are null/empty are omitted on the wire (the harness only writes present fields).
///
/// Adapted from the Sandbox3D module's protocol layer (qcp/modules/sandbox3d).
/// </summary>
public sealed class QcpEnvelope
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";

    [JsonPropertyName("ref")]
    public string? Ref { get; set; }

    public string? Chat { get; set; }
    public string? Name { get; set; }

    /// <summary>The message content (tool args / result / event data / state line).</summary>
    public JsonElement Payload { get; set; }

    [JsonPropertyName("binary_refs")]
    public string[]? BinaryRefs { get; set; }

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static QcpEnvelope FromJson(string json) =>
        JsonSerializer.Deserialize<QcpEnvelope>(json, Options)
        ?? throw new InvalidOperationException("Failed to parse the QCP envelope.");

    /// <summary>Convenience: builds a <c>response</c> envelope with a text payload.</summary>
    public static QcpEnvelope Response(string reqId, string name, string text, string[]? binaryRefs = null) =>
        new()
        {
            Id = "resp-" + Guid.NewGuid().ToString("N")[..12],
            Type = "response",
            Ref = reqId,
            Name = name,
            Payload = JsonSerializer.SerializeToElement(new { text }),
            BinaryRefs = binaryRefs,
        };
}
