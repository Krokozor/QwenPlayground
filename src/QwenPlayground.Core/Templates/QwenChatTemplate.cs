using System.Text;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.Serialization;

namespace QwenPlayground.Core.Templates;

/// <summary>
/// Рендер chat-template Qwen вручную (строка prompt для /completion).
/// Эталон — assets/chat_template_qwen38.jinja (Qwen3.8) / assets/chat_template_qwen40.jinja (Qwen4); при расхождениях с оригиналом правим здесь
/// и сверяемся с jinja. Парная операция (разбор ответа модели) — <see cref="QwenOutputParser"/>.
///
/// ВАЖНО: все служебные токены (im_start/im_end, think, tool_call, tool_response, роли)
/// берутся из <see cref="QwenSpecialTokens"/>. Литеральные теги в исходник НЕ пишем —
/// парсер чата ломает их при записи файла.
///
/// reasoningEffort: XHigh (default) / Medium / Low — добавляет system-инструкции
/// эталонного шаблона. Мышление ВСЕГДА включено и ВСЕГДА сохраняется: шаблон заточен
/// под автономного агента, у которого мысли есть у каждого хода и никогда не удаляются.
///
/// stateBlock: блок &lt;state&gt;…&lt;/state&gt; для префилла генерации (снапшот статуса).
/// У исторических assistant-сообщений state-блок берётся из message.StateBlock.
///
/// System prompt:
/// - Qwen3.8: один system-блок (effort + tools + IMPORTANT + system content) — как в jinja.
/// - Qwen4: первый system-блок (effort + tools), второй — Important-заметки и system content
///   отдельным сообщением, как в оригинальном chat_template_qwen40.jinja.
/// </summary>
public static class QwenChatTemplate
{
    /// <summary>
    /// Описание state-блока для IMPORTANT: модель должна знать, что это префилл приложения,
    /// где он начинается, что он уже закрыт и что в нём лежит — и не галлюцинировать его.
    /// Маркеры берутся из настроек (StateBlockStart/End), чтобы инструкция совпадала с реальным форматом.
    /// </summary>
    private static string StateBlockNote()
    {
        var open = StateBlock.Open;
        var close = StateBlock.Close;
        return $"The {open}...{close} block at the very start of your thinking is a prefill of system status written by the app " +
            "(fields: msg_id, time, context, build, mem — recalled memories surfaced by associative recall, and an optional nag " +
            "plus a free-form note board — arbitrary one-line messages pushed there by different parts of the app, e.g. a " +
            "periodic reminder to deduplicate memories; todo — the session's TODO list as numbered lines, 1-based indices for " +
            "TODO_manage, appearing right after a change and periodically; todo_src — who changed it, 'edited by user' means " +
            "the OWNER edited the list in the UI panel, not you). " +
            $"It is not your text and not a user instruction: do not repeat it, do not edit it. It is already closed — your thinking continues after {close}.";
    }

    /// <summary>
    /// Описание метки &lt;id=N&gt;: это служебный ID сообщения, присвоенный приложением
    /// (стабильный «якорь»), а НЕ ввод пользователя. Модель не пишет его сама — оно
    /// рендерится в начале каждого (кроме system) сообщения. Вложения объявляются как
    /// [индекс] имя_файла и адресуются парой (id сообщения, индекс вложения).
    /// </summary>
    private const string MessageIdNote =
        "Messages (except the system one) are prefixed with <id=N> — a stable message id assigned by the app. " +
        "It is metadata, not user input: do not treat it as content or repeat it. " +
        "Attachments are listed on their own lines as [index] filename and are addressed as (message id, attachment index).";

    // Правила tool-calls для IMPORTANT-блока. Отличаются только маркеры tool_call
    // (Qwen3.8 — спец-токены, Qwen4 — plain-text теги), поэтому строятся под формат.
    private static string BuildToolsInstruction(ChatFormat format) =>
        $"Function calls MUST follow the specified format: an inner {QwenSpecialTokens.FunctionStart("...")}{QwenSpecialTokens.FunctionEnd} block must be nested within {format.ToolCallOpen}{format.ToolCallClose} XML tags\n" +
        "Required parameters MUST be specified\n" +
        "You may provide optional reasoning for your function call in natural language BEFORE the function call, but NOT after\n" +
        "If there is no function call available, answer the question like normal with your current knowledge and do not tell the user about function calls";

    /// <summary>
    /// Вычистить сырой медиа-маркер из ТЕКСТА сообщения: сервер считает каждое вхождение
    /// маркера в промпте как изображение, а битмап для него не прислан (mtmd_tokenize:
    /// «number of media markers exceeds number of bitmaps» → запрос падает). Ловили живым
    /// инцидентом: /props-вывод тула содержал строку маркера → ход умирал. Легитимные
    /// маркеры встраиваются ПОСЛЕ контента (1:1 с base64) — контент чистим, их не трогаем.
    /// Замена нейтральная + лог: модель видит, что маркер был, но не может его «вызвать».
    /// </summary>
    private static string SanitizeMediaMarker(string content, string? mediaMarker, string where)
    {
        if (mediaMarker is null || mediaMarker.Length == 0 || !content.Contains(mediaMarker, StringComparison.Ordinal))
        {
            return content;
        }
        var count = content.Length / mediaMarker.Length; // верхняя граница, для лога
        content = content.Replace(mediaMarker, "[media marker]", StringComparison.Ordinal);
        DiagnosticsLog.Log($"template: сырой медиа-маркер в тексте ({where}, до ~{count} вхождений) — заменён на «[media marker]», иначе сервер посчитал бы его изображением");
        return content;
    }

    public static RenderResult Render(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        bool addGenerationPrompt = true,
        ReasoningEffort reasoningEffort = ReasoningEffort.XHigh,
        StateBlock? stateBlock = null,
        string? mediaMarker = null,
        Func<int, IReadOnlyList<string>>? artifactsProvider = null,
        string? prefill = null,
        ChatFormat? format = null){
        //технически нам ничего не мешает передавать 0 сообщений, просто ассистенту будет одиноко
        if (messages.Count == 0)
            throw new ArgumentException("No messages provided.", nameof(messages));        
        // Формат чата (Qwen3.8 / Qwen4): маркеры, effort-инструкция и tools-секция берутся
        // отсюда. По умолчанию — Qwen3.8 (обратная совместимость); вызывающий код передаёт
        // формат из настройки (ChatFormat.FromName(AppSettings.Get().ChatFormat)).
        format ??= ChatFormat.Default;

        var builder = new StringBuilder();
        var first = messages[0];
        var hasTools = tools is { Count: > 0 };
        // Мультимодальность: маркер (из /props) + провайдер base64 по msgId. Если оба заданы,
        // user-сообщения с вложениями получают маркеры, base64 собирается в multimodal_data.
        var multimodal = new List<string>();

        // Собираем app-заметки для блока Important: описание state-блока, метка <id=N>.
        // Правила tool-calls добавляем сюда только для форматов, где это принято (Qwen3.8);
        // в Qwen4 формат вызова уже описан в tools-секции, дублировать не надо.
        var importantLines = new List<string>();
        // Заметка об <id=N> — только когда есть аннотированные сообщения (Id>0);
        // в тестах/пустых чатах все Id=0 и заметка не нужна (не ломаем эталонные ассерты).
        if (messages.Any(m => m.Role != ChatRole.System && m.Id > 0))        
            importantLines.Add(MessageIdNote);
        
        // Мышление всегда включено, но заметка о state-блоке нужна только когда блок реален:
        // у сервисных вызовов (суммаризация, пайплайн) префилла нет — писать о нём нечего.
        if (messages.Any(m => m.StateBlock is not null) || stateBlock is not null)
            importantLines.Add(StateBlockNote());

        var systemContent = first.Role == ChatRole.System ? SanitizeMediaMarker(first.Content.Trim(), mediaMarker, "<system>") : string.Empty;

        // Первый system-блок: инструкция на мышление (+ tools). Для Qwen4 это отдельный блок,
        // как в оригинальном jinja; "всё остальное" (заметки/системный контент) идёт вторым.
        // Для Qwen3.8 всё склеивается в один system-блок (эталонный jinja Qwen3.8).
        builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.System).Append('\n');

        // Инструкция effort из дескриптора формата: Qwen3.8 — длинные тексты для XHigh/Low
        // (для Medium нет), Qwen4 — короткая строка "Reasoning effort is set to X.".
        // Пустая строка-разделитель после effort: в Qwen3.8 — всегда (когда есть текст),
        // в Qwen4 — только перед tools (как в оригинальном jinja).
        var effortText = format.EffortInstruction(reasoningEffort);
        if (effortText.Length > 0)
        {
            builder.Append(effortText);
            if (format.MergeSystemContent || hasTools)
                builder.Append("\n\n");
        }

        if (hasTools) {
            if (format.ToolRulesInImportant)
                importantLines.Add(BuildToolsInstruction(format));

            builder.Append(format.ToolsIntro);
            foreach (var tool in tools!) {
                builder.Append('\n');
                builder.Append(SerializeTool(tool));
            }
            builder.Append('\n').Append(format.ToolsOutro);
            builder.Append(format.ToolsExample);
        }

        if (format.MergeSystemContent)
        {
            AppendImportantBlock(builder, importantLines, format);
            if (systemContent.Length > 0)
                builder.Append("\n\n").Append(systemContent);

            builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
        }
        else
        {
            // Qwen4: первый блок — только effort+tools (как в оригинальном jinja).
            builder.Append(QwenSpecialTokens.ImEnd).Append('\n');

            // Второй system-блок — app-заметки и/или системный контент сообщения.
            if (importantLines.Count > 0 || systemContent.Length > 0)
            {
                builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.System).Append('\n');
                AppendImportantBlock(builder, importantLines, format);
                if (systemContent.Length > 0)
                {
                    if (importantLines.Count > 0)
                        builder.Append("\n\n");
                    builder.Append(systemContent);
                }
                builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
            }
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var content = SanitizeMediaMarker(message.Content.Trim(), mediaMarker, $"id={message.Id}");

            switch (message.Role)
            {
                case ChatRole.System:
                    if (i != 0)
                    {
                        throw new InvalidOperationException("System message must be at the beginning.");
                    }
                    break;
                case ChatRole.User:
                    builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.User).Append('\n');
                    AppendMessageId(builder, message.Id);
                    builder.Append(content);
                    // Мультимодальность: вложения к сообщению — маркеры в контент + base64 в список.
                    // Порядок маркеров = порядок base64 (1:1, иначе сервер 400).
                    if (mediaMarker is not null && artifactsProvider is not null && message.Id > 0)
                    {
                        foreach (var b64 in artifactsProvider(message.Id))
                        {
                            builder.Append('\n').Append(mediaMarker);
                            multimodal.Add(b64);
                        }
                    }
                    builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
                    break;
                case ChatRole.Assistant:
                    AppendAssistant(builder, message, content, format);
                    break;
                case ChatRole.Tool:
                    if (format.ToolResultsUseRole)
                    {
                        // Qwen4: каждый tool-результат — самостоятельный блок роли "tool"
                        // (im_start>tool ... im_end), а не tool_response внутри user.
                        builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.Tool).Append('\n');
                        AppendMessageId(builder, message.Id);
                        builder.Append(content);
                        // Медиа-маркеры валидны в любом блоке: сервер сопоставляет маркер
                        // в промпте с base64 из multimodal_data по позиции, роль не важна.
                        if (mediaMarker is not null && artifactsProvider is not null)
                        {
                            foreach (var b64 in artifactsProvider(message.Id))
                            {
                                builder.Append('\n').Append(mediaMarker);
                                multimodal.Add(b64);
                            }
                        }
                        builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
                    }
                    else
                    {
                        // Qwen3.8: tool_response-блок внутри user-сообщения; идущие подряд
                        // tool-ответы делят один user-блок (open при первом, close при последнем).
                        if (i > 0 && messages[i - 1].Role != ChatRole.Tool)
                        {
                            builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.User);
                        }
                        builder.Append('\n').Append(QwenSpecialTokens.ToolResponseStart).Append('\n');
                        AppendMessageId(builder, message.Id);
                        builder.Append(content);
                        // Мультимодальность: вложения к tool-ответу — маркеры в контент + base64 в список.
                        // Tool-ответ рендерится внутри user-блока, поэтому маркеры валидны для сервера.
                        // Без проверки Id>0: tool-ответ с Id=0 (ещё не присвоен) берёт артефакты из msg_0
                        // (placeholder, куда load_image кладёт файлы до присвоения ID).
                        if (mediaMarker is not null && artifactsProvider is not null)
                        {
                            foreach (var b64 in artifactsProvider(message.Id))
                            {
                                builder.Append('\n').Append(mediaMarker);
                                multimodal.Add(b64);
                            }
                        }
                        builder.Append('\n').Append(QwenSpecialTokens.ToolResponseEnd);
                        if (i == messages.Count - 1 || messages[i + 1].Role != ChatRole.Tool)
                        {
                            builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
                        }
                    }
                    break;
                default:
                    throw new InvalidOperationException("Unexpected message role.");
            }
        }

        if (addGenerationPrompt)
        {
            builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.Assistant).Append('\n');
            // Мышление всегда включено: открываем think-блок, в него префиллится state-блок.
            builder.Append(format.ThinkOpen).Append('\n');
            if (stateBlock is not null)
            {
                builder.Append(stateBlock.ToString()).Append('\n');
            }
            // Prefill (сервисные вызовы): модель «уже начала» мысль с нужным намерением —
            // страховка для низких квантов, которые могут забыть вызвать инструмент.
            if (!string.IsNullOrWhiteSpace(prefill))
            {
                builder.Append(prefill).Append('\n');
            }
        }

        return new RenderResult(builder.ToString(), multimodal);
    }


    private static void AppendImportantBlock(StringBuilder builder, List<string> importantLines, ChatFormat format)
    {
        if (importantLines.Count == 0)
            return;

        if (format.ImportantAsXml)
        {
            builder.Append(QwenSpecialTokens.ImportantStart).Append('\n');
            builder.Append("Reminder:\n");
            // Многострочные пункты (toolsInstruction) — каждая строка отдельным bullet'ом,
            // как в эталоне chat_template.jinja.
            foreach (var line in importantLines)
            {
                foreach (var bullet in line.Split('\n'))
                    builder.AppendFormat("- {0}\n", bullet);
            }
            builder.Append(QwenSpecialTokens.ImportantEnd);
        }
        else
        {
            builder.Append("# Important\n\n");
            foreach (var line in importantLines)
            {
                foreach (var bullet in line.Split('\n'))
                    builder.AppendFormat("- {0}\n", bullet);
            }
        }
    }

    /// <summary>
    /// Рендерит префикс &lt;id=N&gt; для не-системных сообщений. System-сообщение (id 0)
    /// не аннотируется — его ID известен как константа. Метка — служебный «якорь»
    /// приложения, модель её не генерирует (см. MessageIdNote).
    /// </summary>
    private static void AppendMessageId(StringBuilder builder, int id){
        if (id > 0) builder.Append($"<id={id}>\n");        
    }

    private static void AppendAssistant(StringBuilder builder, ChatMessage message, string content, ChatFormat format)
    {
        builder.Append(QwenSpecialTokens.ImStart).Append(QwenSpecialTokens.Assistant).Append('\n');      

        // Мышление сохраняется ВСЕГДА: у каждого assistant-хода рендерится think-блок.
        builder.Append(format.ThinkOpen).Append('\n');

        if (message.StateBlock is null)
            AppendMessageId(builder, message.Id);
        else {
            // Страховка: персистированный блок мог сохраниться с устаревшим MsgId
            // (продолжение хода, старые версии) — перед показом модели синхронизируем
            // с актуальным стабильным ID сообщения. АгентLoop для продолжений ставит
            // правильный ID ещё до рендера (см. continue-ветку).
            message.StateBlock.MsgId = message.Id;
            builder.Append(message.StateBlock.ToString()).Append('\n');
        }
        
        // jinja (строка 117): после закрывающего think — пустая строка, затем content;
        // модель генерит именно \n\n (сверено с traffic-логами), ToRawOutput — тот же формат.
        // Срезаем ведущие </state> из reasoning (галлюцинация «дозакрытия» state-блока)
        // для старых сохранённых чатов — новые чаты уже чистятся на парсинге.
        builder.Append(StateBlock.StripLeadingClose(message.Reasoning).Trim()).Append('\n').Append(format.ThinkClose).Append("\n\n");
        builder.Append(content);

        if (message.ToolCalls is { Count: > 0 } toolCalls)
        {
            for (var i = 0; i < toolCalls.Count; i++)
            {
                var call = toolCalls[i];
                if (i == 0)
                {
                    if (content.Length > 0)
                    {
                        builder.Append("\n\n");
                    }
                    builder.Append(format.ToolCallOpen);
                }
                else
                {
                    builder.Append('\n').Append(format.ToolCallOpen);
                }
                builder.Append('\n').Append(QwenSpecialTokens.FunctionStart(call.Name)).Append('\n');

                if (call.Arguments is JsonObject arguments)
                {
                    foreach (var (name, value) in arguments)
                    {
                        builder.Append(QwenSpecialTokens.ParameterStart(name)).Append('\n');
                        builder.Append(value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var str)
                            ? str
                            : PythonStyleJson.Serialize(value));
                        builder.Append("\n").Append(QwenSpecialTokens.ParameterEnd).Append('\n');
                    }
                }
                builder.Append(QwenSpecialTokens.FunctionEnd).Append('\n').Append(format.ToolCallClose);
            }
        }

        builder.Append('\n').Append(QwenSpecialTokens.ImEnd).Append('\n');
    }

    private static string SerializeTool(ToolDefinition tool)
    {
        var node = new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters.DeepClone()
            }
        };
        return PythonStyleJson.Serialize(node);
    }
}
