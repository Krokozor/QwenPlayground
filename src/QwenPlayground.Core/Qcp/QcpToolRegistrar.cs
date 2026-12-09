using System.Globalization;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Генерирует ToolEntry для каждого тула подключённых QCP-модулей (docs/QCP.md).
/// Имя: {module}_{tool} (без префикса "qcp_"). Group: ToolGroup.Qcp.
/// При коллизии с built-in тулом — warn + skip.
///
/// Perceptual action convention: ответ tool-вызова может нести 0..N бинарных фреймов
/// (рендеры) — QcpClient уже собирает их; здесь мы отдаём текстовую часть, а бинари
/// прикрываются на уровне ToolExecutionResult (см. QcpTools / Phase 4.3).
/// </summary>
public static class QcpToolRegistrar
{
    /// <summary>
    /// Зарегистрировать все QCP-тулы в реестре. Возвращает список предупреждений
    /// (коллизии) и число зарегистрированных тулов.
    /// </summary>
    public static (int Registered, List<string> Warnings) RegisterAll(ToolRegistry registry, QcpServerManager manager)
    {
        var warnings = new List<string>();
        var registered = 0;

        // Сначала снимаем старые QCP-тулы: и подключённых модулей (переподключение),
        // и ВСЕХ настроенных — иначе тулы отключённого модуля остаются в реестре вися
        // мёртвым (вызов вернёт ошибку вместо честного «модуля нет»).
        var toClear = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (moduleName, _) in manager.Clients) toClear.Add(moduleName);
        foreach (var name in manager.GetConfiguredNames()) toClear.Add(name);
        foreach (var name in toClear)
            registry.UnregisterByPrefix(name + "_");

        foreach (var (moduleName, client) in manager.Clients)
        {
            if (client.Capabilities is null) continue;
            foreach (var tool in client.Capabilities.Tools)
            {
                var toolName = $"{moduleName}_{tool.Name}";

                var definition = new ToolDefinition
                {
                    Name = toolName,
                    Description = tool.Description,
                    Parameters = tool.Input as JsonObject ?? DefaultSchema(),
                    Group = ToolGroup.Qcp
                };

                var entry = new ToolEntry
                {
                    Definition = definition,
                    Execute = async (arguments, context, ct) =>
                    {
                        var qcpManager = QcpService.Instance;
                        if (qcpManager is null)
                            return new ToolExecutionResult("Error: QCP service not initialized.", null);
                        try
                        {
                            // Coerce string arguments to the JSON types the tool's schema declares
                            // (bughunt iter-4, BUG 1): the harness's tool-call parser (QwenOutputParser)
                            // delivers every value as a STRING, but QCP modules parse strictly per their
                            // JSON schema — without coercion every numeric/boolean argument silently falls
                            // back to the module's default (e.g. desktop coordinates collapse to (0,0)).
                            var payload = CoerceArguments(arguments as JsonObject, definition.Parameters as JsonObject);
                            var result = await qcpManager.CallToolAsync(toolName, payload, ct);
                            // Perceptual action: бинарные фреймы (рендеры) пишем в файлы
                            // сессии и отдаём пути в AttachmentPaths — AgentLoop
                            // авто-прикрепляет их к tool-сообщению (модель видит в рендере,
                            // как скриншоты browser). В тексте — только text-часть.
                            var paths = SaveBinaries(result, context);
                            return new ToolExecutionResult(
                                result.Text, null,
                                paths.Count > 0 ? paths : null);
                        }
                        catch (QcpException ex)
                        {
                            return new ToolExecutionResult($"QCP error [{ex.Code}]: {ex.Message}", null);
                        }
                        catch (Exception ex)
                        {
                            return new ToolExecutionResult($"Error: {ex.Message}", null);
                        }
                    }
                };

                if (registry.TryRegister(entry))
                {
                    registered++;
                }
                else
                {
                    warnings.Add($"QCP tool '{toolName}' skipped: name collides with built-in tool. " +
                                  $"Rename the QCP module (currently '{moduleName}') to avoid the collision.");
                }
            }
        }

        return (registered, warnings);
    }

    /// <summary>Удалить все QCP-тулы из реестра.</summary>
    public static int UnregisterAll(ToolRegistry registry, QcpServerManager manager)
    {
        var removed = 0;
        foreach (var (moduleName, _) in manager.Clients)
        {
            removed += registry.UnregisterByPrefix(moduleName + "_");
        }
        return removed;
    }

    private static JsonObject DefaultSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject()
    };

    /// <summary>
    /// Coerces tool-call argument values to the JSON types the tool's schema declares.
    /// The harness's tool-call parser (QwenOutputParser) delivers EVERY parameter value as a STRING
    /// (the Qwen special-token wire format is text). QCP modules parse strictly per their JSON schema
    /// (GetInt wants a Number, GetBool wants a bool), so without coercion every numeric/boolean
    /// argument silently falls back to the module's default — e.g. desktop coordinates collapse to
    /// (0,0) and a click hits the top-left corner (bughunt iter-4, BUG 1). Coercing here — where the
    /// schema is known — fixes it for every QCP module at once.
    /// Only STRING values are coerced; already-typed values (number/bool/object/array/null) pass
    /// through untouched, and an unparseable value stays a string (the module applies its default).
    /// Built-in tools are NOT affected (they receive the raw string arguments and parse them leniently).
    /// </summary>
    /// <remarks>internal (not private) so QcpToolRegistrarTests can pin the coercion table
    /// directly — this is the bughunt iter-4 BUG 1 fix and must not regress.</remarks>
    internal static JsonObject? CoerceArguments(JsonObject? arguments, JsonObject? schema)
    {
        if (arguments is null) return null;
        if (schema?["properties"] is not JsonObject props) return arguments;

        var result = new JsonObject();
        foreach (var (key, value) in arguments)
        {
            // Only coerce strings; anything already typed passes through unchanged.
            if (value is JsonValue jv && jv.TryGetValue<string>(out var s))
            {
                string? type = props[key] is JsonObject propSchema &&
                               propSchema["type"] is JsonValue typeNode &&
                               typeNode.TryGetValue<string>(out var t)
                    ? t
                    : null;
                switch (type)
                {
                    case "number":
                    case "integer":
                        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                            result[key] = i;
                        else if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                            result[key] = d;
                        else
                            result[key] = s;
                        break;
                    case "boolean":
                        if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) result[key] = true;
                        else if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) result[key] = false;
                        else result[key] = s;
                        break;
                    default:
                        result[key] = s;
                        break;
                }
            }
            else
            {
                // Already typed (number/bool/object/array/null): re-parse into a detached
                // node. Assigning the original throws "The node already has a parent" —
                // it still belongs to `arguments`. (Unreachable in the normal string-only
                // tool-call flow, but the documented contract is "typed values pass
                // through", so make it true.)
                result[key] = value is null ? null : JsonNode.Parse(value.ToJsonString());
            }
        }
        return result;
    }

    /// <summary>
    /// Сохраняет бинарные фреймы (рендеры) в файлы сессии и возвращает пути. Файлы:
    /// &lt;sessionDir&gt;/artifacts/qcp/&lt;tool&gt;_&lt;ts&gt;_&lt;id&gt;.&lt;ext&gt;.
    /// Без сессии (тесты/оркестратор) — пусто (best-effort). Пути отдаёт AgentLoop
    /// авто-прикрепляет к tool-сообщению (мультимодальные артефакты).
    /// </summary>
    private static List<string> SaveBinaries(QcpResponse result, ToolContext context)
    {
        var paths = new List<string>();
        if (result.Binaries.Count == 0)
            return paths;

        var sessionDir = context.SessionDir;
        if (sessionDir is null)
            return paths;

        var dir = Path.Combine(sessionDir, "artifacts", "qcp");
        try
        {
            Directory.CreateDirectory(dir);
            var ts = DateTime.Now.ToString("HHmmss");
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var bin in result.Binaries)
            {
                var ext = QcpFrame.ExtensionFor(bin.MimeTag);
                var safeId = new string(bin.Id.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
                var fileName = $"{result.Envelope.Name ?? "qcp"}_{ts}_{safeId}.{ext}";
                var path = Path.Combine(dir, fileName);
                File.WriteAllBytes(path, bin.Data);
                paths.Add(path);
            }
        }
        catch
        {
            // Non-critical: если файлы не сохранить, в тексте будет только text-часть.
        }
        return paths;
    }
}
