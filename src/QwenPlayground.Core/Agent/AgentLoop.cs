using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.Inference;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.SelfBuild;
using QwenPlayground.Core.Sessions;
using QwenPlayground.Core.Settings;
using QwenPlayground.Core.Templates;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.Agent;

/// <summary>
/// Агентный цикл: рендер промпта → стриминг → парсинг ответа → выполнение tool_calls → повтор.
/// Завершается, когда модель ответила без tool_calls (или после maxNags напоминаний,
/// если включён nagOnNoToolCall), либо по лимиту итераций.
///
/// Ход работы наружу отдаётся потоком <see cref="AgentEvent"/>, поэтому UI и
/// оркестратор могут отображать прогресс, не зная деталей цикла. Выполнение
/// инструментов подменяется через toolExecutor — так оркестратор перехватывает
/// координационные инструменты (say/spawn_agent/...), не трогая сам цикл.
/// </summary>
public sealed class AgentLoop
{
    private readonly ToolRegistry _tools;

    public AgentLoop(ToolRegistry tools)
    {
        _tools = tools;
    }

    public const string DefaultNagText =
        "Continue. If the task is not finished, keep working and use tools. If it is finished, give a brief final answer.";

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentLoopRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Конфигурация читается из профиля скоупа на старте хода (pull-модель):
        // значения фиксируются локально — смена настройки в UI влияет со СЛЕДУЮЩЕГО хода,
        // текущий идёт в стабильном профиле. Переопределения реквеста сильнее настроек.
        var runtime = request.Runtime ?? Runtime.AgentRuntime.Main;
        var settings = runtime.SettingsProvider();
        var generation = request.Generation ?? settings.ToGenerationOptions();
        // Пиннинг слота (SlotAllocation): проставляется в options — клиент кладёт id_slot
        // в тело /completion. Инстанс generation на ход свежий (см. GenerationOptions.IdSlot).
        if (request.SlotId is { } slotId)
        {
            generation.IdSlot = slotId;
        }
        var maxIterations = request.MaxIterations ?? settings.MaxIterations;
        var sanityCheckInterval = request.SanityCheckInterval ?? settings.SanityCheckInterval;
        var reasoningEffort = request.ReasoningEffort ?? settings.ReasoningEffort;
        // Формат чата (Qwen3.8 / Qwen4) — из настройки, фиксируется на ход (как reasoningEffort).
        var chatFormat = ChatFormat.FromName(settings.ChatFormat);

        // Локали повторяют прежнюю сигнатуру: тело цикла не менялось при переходе
        // на параметр-объект (AgentLoopRequest) — только точка входа.
        // Отмена приходит двумя путями (поле запроса и WithCancellation у await foreach) —
        // объединяем в один токен.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, request.CancellationToken);
        var conversation = request.Conversation;
        var endpoint = settings.Endpoint;
        var nagOnNoToolCall = request.NagOnNoToolCall;
        var nagText = request.NagText;
        var maxNags = request.MaxNags;
        var continueLastAssistant = request.ContinueLastAssistant;
        var allowToolExecution = request.AllowToolExecution;
        var toolDefinitions = request.ToolDefinitions;
        var toolDefinitionsProvider = request.ToolDefinitionsProvider;
        var stateProvider = request.StateProvider;
        var systemPromptProvider = request.SystemPromptProvider;
        var toolExecutor = request.ToolExecutor;
        var contextBudgetGuard = request.ContextBudgetGuard;
        var multimodal = request.Multimodal;
        var sessionDir = request.SessionDir;
        cancellationToken = linkedCts.Token;

        using var client = request.CompletionSourceFactory?.Invoke(endpoint) ?? new LlmCompletionClient(endpoint);
        var nags = 0;
        var iterationsSinceSanity = 0;
        IReadOnlyList<string>? multimodalData = null;

        var bound = maxIterations > 0 ? maxIterations : int.MaxValue;
        DiagnosticsLog.Log($"AgentLoop: begin (maxIterations={maxIterations}, endpoint={endpoint})");
        // Loop-guard (дизайн владельца, v2 2026-11-06, область сужена в v3 2026-11-12):
        // хеш-дедупликация тул-вызовов. Дубликаты вырезаются из assistant-сообщения ДО
        // попадания в разговор (ApplyLoopGuard → LoopGuard.RemoveDuplicates) — в контекст
        // они не попадают вовсе: нет маркеров, нет грязного вывода, нет tool-сообщений
        // (каждый оставшийся вызов имеет ровно один ответ — шаблон well-formed).
        // Область: строго внутри ОДНОГО сообщения (seen-набор создаётся свежим на каждое
        // сообщение). Повтор того же вызова в ДРУГОМ сообщении — легитимный сценарий
        // (убил процесс и перезапустил тот же shell-вызов) — per-turn набор вырезал такие
        // вызовы, а если вырезанный был единственным, цикл завершался молча: nag не
        // доставлялся, модель и владелец видели «ответ без действия» (инцидент 2026-11-12,
        // сессия 68992f38: shell --debug-lights вырезан как дубль вызова 18 минут назад).
        var loopGuardCuts = 0;
        var loopGuardNagPending = false;
        // v3: вырезает дубликаты В ПРЕДЕЛАХ списка вызовов одного сообщения; вырезано
        // что-то — счётчик + nag на следующей итерации.
        void ApplyLoopGuard(ref IReadOnlyList<ToolCall>? calls, int iterationNumber)
        {
            var filtered = LoopGuard.RemoveDuplicates(calls, new HashSet<string>());
            if (ReferenceEquals(filtered, calls))
            {
                return;
            }
            var removed = (calls?.Count ?? 0) - (filtered?.Count ?? 0);
            loopGuardCuts += removed;
            loopGuardNagPending = true;
            DiagnosticsLog.Log($"AgentLoop: iteration {iterationNumber + 1}: loop-guard removed {removed} duplicate tool call(s) from assistant message (turn total={loopGuardCuts})");
            calls = filtered;
        }
        for (var iteration = 0; iteration < bound; iteration++)
        {
            DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1} begin");
            // «Отправить при следующей возможности»: пользователь вооружил очередь во
            // время хода — вставляем его сообщение в разговор ПОСЛЕ инструментов
            // предыдущей итерации, ПЕРЕД следующим вызовом модели. Провайдер сам
            // добавляет сообщение в разговор (конвертацию), снимает вооружение и
            // очищает ввод; цикл не добавляет его повторно. Первая итерация — исключение
            // (очередь ещё не могла быть вооружена: ход только начался).
            if (iteration > 0 && request.QueuedMessageProvider is { } queuedProvider)
            {
                var queued = queuedProvider();
                if (queued is not null)
                {
                    DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: queued user message injected (id={queued.Id})");
                }
            }
            // Бюджет контекста: результат инструментов предыдущей итерации (иногда огромный —
            // файлы, картинки) уже лежит в conversation. Следующий рендер будет больше последнего
            // запроса, поэтому проверяем/сжимаем ДО рендера — иначе переполнение окна ударит
            // при отправке следующего сообщения (сервер вернёт 400).
            if (contextBudgetGuard is not null)
            {
                DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: context budget guard begin");
                await contextBudgetGuard(cancellationToken);
                DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: context budget guard done");
            }

            // Список инструментов: свежий на КАЖДОЙ итерации (ToolDefinitionsProvider) — после
            // activate_shelf СЕРЕДИНЕ хода новая полка доступна со следующей итерации
            // (системный промпт и так пересобирается на итерацию — список следует за ним).
            // null-провайдер — снапшот старта хода (ToolDefinitions).
            var definitions = toolDefinitionsProvider?.Invoke() ?? toolDefinitions ?? _tools.Definitions;

            string prompt;
            ChatMessage? continued = null;
            // State-блок (msg_id, время, контекст, сборка, nag) — свежий на каждом рендере.
            // Вставляется в начало мысли как префилл; ниже пришивается к сообщению,
            // так что блок перистируется с сообщением — модель видит эволюцию статуса.
            var stateBlock = stateProvider?.Invoke(conversation);
            // Sanity-check nag: много итераций без самопроверки — напомнить полем внутри state-блока.
            // Счётчик сбрасывается вызовом инструмента sanity_check (ниже).
            if (sanityCheckInterval > 0 && iterationsSinceSanity >= sanityCheckInterval)
            {
                stateBlock = StateBlock.WithNag(stateBlock,
                    $"{iterationsSinceSanity} iterations without a self-check. Call sanity_check: what are you doing, is there progress, should you change strategy?");
            }
            // Loop-guard nag: итерация после вырезания дубликатов — один раз (семантика nag;
            // перезаписывает sanity-nag за итерацию — он важнее).
            if (loopGuardNagPending)
            {
                loopGuardNagPending = false;
                stateBlock = StateBlock.WithNag(stateBlock,
                    $"loop-guard: {loopGuardCuts} duplicate tool call(s) removed this turn (identical name+args). " +
                    "They did not enter the context and were not executed. You are losing stability — " +
                    "tighten up and think more carefully: change strategy or ask, do not repeat the same calls.");
            }
            iterationsSinceSanity++;
            // Копия для рендера (ChatLog здесь читается, не мутируется); инъекция системы — как раньше.
            var messages = new List<ChatMessage>(conversation);
            if (systemPromptProvider is not null)
            {
                var systemContent = systemPromptProvider(conversation);
                if (systemContent is not null)
                {
                    messages = SystemPromptInjection.Apply(messages, systemContent);
                }
            }
            if (iteration == 0 && continueLastAssistant &&
                conversation.Count > 0 && conversation[^1].Role == ChatRole.Assistant)
            {
                continued = conversation[^1];
                // Блок собран с MsgId = «следующий» ID (счётчик), но сообщение-продолжение
                // уже имеет СВОЙ стабильный ID — подменяем, иначе модель видит в префилле
                // чужой msg_id (и персистится блок с ним). Рендер истории синхронизирует
                // MsgId повторно (AppendAssistant) — это страховка для старых записей.
                if (stateBlock is not null)
                {
                    stateBlock.MsgId = continued.Id;
                }
                prompt = QwenChatTemplate.Render(
                             messages.GetRange(0, messages.Count - 1),
                             definitions, addGenerationPrompt: true, reasoningEffort: reasoningEffort, stateBlock: stateBlock, format: chatFormat)
                         .Prompt + continued.ToRawOutput(chatFormat);
            }
            else
            {
                var renderResult = QwenChatTemplate.Render(messages, definitions,
                    addGenerationPrompt: true, reasoningEffort: reasoningEffort, stateBlock: stateBlock,
                    mediaMarker: multimodal?.MediaMarker, artifactsProvider: multimodal?.ArtifactsProvider, format: chatFormat);
                prompt = renderResult.Prompt;
                multimodalData = renderResult.MultimodalData;
            }

            var raw = new StringBuilder(continued?.ToRawOutput(chatFormat) ?? string.Empty);
            DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: render done ({prompt.Length} chars), stream begin");
            // «Диагностика»: слот используется этой сессией (владелец для метки «застыл»;
            // фаза 3, план 2026-09-28 — раньше запись была в клиенте, который не знает
            // сессию, и владельца не было).
            if (generation.IdSlot is { } usedSlot)
            {
                QwenPlayground.Core.Inference.SlotUsageTracker.Record(
                    usedSlot,
                    request.SessionDir is { Length: > 0 } dir
                        ? Path.GetFileName(dir.TrimEnd('/', '\\'))
                        : "chat");
            }
            var streamStart = System.Diagnostics.Stopwatch.StartNew();
            var chunkCount = 0;
            await foreach (var chunk in client.StreamAsync(prompt, generation, multimodalData, cancellationToken))
            {
                raw.Append(chunk);
                chunkCount++;
                yield return new TokenEvent(chunk);
            }
            DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: stream done ({raw.Length} chars, {chunkCount} chunks, {streamStart.ElapsedMilliseconds}ms)");

            // Обрыв стрима (EOF без stop-маркера) — НЕ штатное завершение: сервер закрыл
            // поток досрочно (крах/таймаут/перезапуск llama.cpp). Часть ответа уже в raw
            // (возможен незакрытый tool-call) — парсим дальше, но помечаем явно: и в
            // GenerationInfo (персистентно, для диагностики), и в анонсах (модель видит
            // в следующем state-блоке, что предыдущий ход оборвался).
            var streamAborted = client.LastStreamAborted;
            if (streamAborted)
            {
                DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: STREAM ABORTED by server — partial answer ({raw.Length} chars) treated as suspect");
                AnnouncementBoard.Push("stream-abort",
                    $"Ответ модели в итерации {iteration + 1} оборвался: сервер закрыл стрим без stop-маркера (крах/таймаут/перезапуск llama.cpp). Накоплено {raw.Length} символов — ответ, вероятно, неполный.");
            }

            // Qwen4: llama.cpp стрипает спец-токены (</think>/<tool_call>/…) из content/стрима;
            // парсим восстановленный raw из output token-ids. Qwen3.8/fallback — accumulated raw.
            // ВАЖНО: для continued (продолжение) raw уже содержит prefill+accumulated — не трогаем.
            string rawModelText;
            try { rawModelText = (continued is null ? await client.GetLastRawTextAsync(cancellationToken) : null) ?? string.Empty; }
            catch { rawModelText = string.Empty; }
            var parseInput = continued is not null ? raw.ToString() : (rawModelText.Length > 0 ? rawModelText : raw.ToString());
            DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: parseInput ({parseInput.Length} chars): {parseInput[..Math.Min(500, parseInput.Length)]}...");
            var message = continued ?? QwenOutputParser.ParseAssistant(parseInput, chatFormat);
            // Префилл не входит в ответ модели — снапшот пришиваем явно: блок, который
            // модель видела в начале мысли, тот же сохраняется с сообщением.
            if (stateBlock is not null)
            {
                message.StateBlock = stateBlock;
            }
            // TrafficLog: для continued — raw (prefill+accumulated), для нового — parseInput (rawModelText или raw).
            TrafficLog.Log(prompt, continued is not null ? raw.ToString() : parseInput);
            if (continued is not null)
            {
                var reparsed = QwenOutputParser.ParseAssistant(raw.ToString(), chatFormat);   // continued: prefill + accumulated
                continued.Reasoning = reparsed.Reasoning;
                continued.Content = reparsed.Content;
                // Loop-guard v2: дубликаты вырезаем из репарсенного списка (сообщение
                // уже в разговоре — обновление in place, тот же объект).
                var reparsedCalls = reparsed.ToolCalls;
                ApplyLoopGuard(ref reparsedCalls, iteration);
                continued.ToolCalls = reparsedCalls;
                continued.ThinkingClosed = reparsed.ThinkingClosed;
            }
            else
            {
                // ChatLog.Add присваивает стабильный ID сразу: финализация инструментов и
                // рендеры следующей итерации видят его без отложенной нумерации.
                // Loop-guard v2: дубликаты вырезаем ДО добавления в разговор.
                var messageCalls = message.ToolCalls;
                ApplyLoopGuard(ref messageCalls, iteration);
                message.ToolCalls = messageCalls;
                conversation.Add(message);
            }
            // Токены промпта: ТОЛЬКО фактические значения сервера. Сначала usage ответа
            // (tokens_evaluated — сколько реально ушло в модель); если usage не пришёл —
            // запрашиваем точное количество у сервера (/tokenize). Если и он молчит —
            // остаёмся с null («неизвестно», UI показывает ?), никаких оценок chars/4.
            var promptTokens = client.LastUsage?.PromptTokens
                               ?? await client.CountTokensAsync(prompt, cancellationToken);
            // Полный промпт — копия растущего чата на каждый ход: по умолчанию не пишем в
            // историю (Setting SaveGenerationPrompts), чтобы не раздувать chat.json. Вкл —
            // сохраняем, кнопка «промпт» в UI даст точный срез для диагностики.
            message.Generation = new GenerationInfo
            {
                Prompt = AppSettings.Get().SaveGenerationPrompts ? prompt : string.Empty,
                RawOutput = continued is not null ? raw.ToString() : parseInput,
                PromptTokens = promptTokens,
                CompletionTokens = client.LastUsage?.CompletionTokens,
                MaxTokens = generation.MaxTokens,
                StreamAborted = streamAborted
            };
            yield return new AssistantMessageEvent(message);

            if (message.ToolCalls is not { Count: > 0 } toolCalls)
            {
                if (nagOnNoToolCall && nags < maxNags)
                {
                    nags++;
                    DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: no tool calls, nag {nags}/{maxNags}");
                    var nag = ChatMessage.User(nagText ?? DefaultNagText);
                    conversation.Add(nag);
                    yield return new NagEvent(nag.Content);
                    continue;
                }
                DiagnosticsLog.Log($"AgentLoop: done (no tool calls, {iteration + 1} iterations)");
                yield return new AgentDoneEvent();
                yield break;
            }

            // Режим без инструментов (single-чат): разметка tool_call в выводе — шум
            // модели, инструменты ей не рекламировались. Сообщение уже в истории, завершаемся.
            if (!allowToolExecution)
            {
                yield return new AgentDoneEvent();
                yield break;
            }

            // Контекст инструментов: стандартные поля + доступ к сообщениям разговора по ID
            // (для message_edit_content и т.п. — мета-данные сообщений). conversation —
            // стабильная ссылка, доступы всегда видят актуальное состояние.
            // Взаимодействие с пользователем инструменты тянут из скоупа контекста
            // (у main это оконный фасад AgentInteraction).
            ChatMessage? FindById(int id) =>
                conversation.FirstOrDefault(m => m.Id == id && m.Role != ChatRole.System);
            // Авторизация (фаза 2, план 2026-09-28): разрешено ровно то, что рекламируется
            // модели в ЭТОЙ итерации (definitions) — «рекламируется = разрешено» по построению.
            // null — ход без списка (рекламируется весь реестр) → все инструменты.
            var allowedTools = toolDefinitionsProvider is not null || toolDefinitions is not null
                ? definitions.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            // Рабочая папка (план 2026-10-01): своя у сессии, живое значение — читается
            // на итерацию, поэтому set_session_root действует со следующей итерации того
            // же хода. Не задана — глобальная настройка скоупа (дефолт).
            var sessionRoot = request.SessionRoot?.Invoke();
            var projectRoot = string.IsNullOrWhiteSpace(sessionRoot) ? settings.ProjectRoot : sessionRoot!.Trim();
            var toolContext = new ToolContext(projectRoot,
                FindById,
                (id, content) =>
                {
                    var m = FindById(id);
                    if (m is null)
                    {
                        return false;
                    }
                    m.Content = content;
                    return true;
                },
                sessionDir,
                conversation,
                request.OnFactSaved,
                runtime,
                QwenPlayground.Core.Settings.AppSettings.Get().AdditionalWorkspaces,
                request.SlotId,
                allowedTools,
                request.SetSessionRoot);
            foreach (var call in toolCalls)
            {
                var arguments = call.Arguments as JsonObject ?? new JsonObject();
                // Loop-guard v2: дубликаты уже вырезаны из сообщения до его попадания в
                // разговор (ApplyLoopGuard) — здесь остаются только уникальные вызовы.
                DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: tool call '{call.Name}' begin");
                var toolStart = System.Diagnostics.Stopwatch.StartNew();
                yield return new ToolCallStartedEvent(call.Name, arguments);
                var execution = toolExecutor is not null
                    ? await toolExecutor(call.Name, arguments, toolContext, cancellationToken)
                    : await _tools.ExecuteDetailedAsync(call.Name, arguments, toolContext, cancellationToken);
                DiagnosticsLog.Log($"AgentLoop: iteration {iteration + 1}: tool call '{call.Name}' done ({toolStart.ElapsedMilliseconds}ms, result {execution.Text.Length} chars)");
                var toolMessage = ChatMessage.Tool(execution.Text);
                conversation.Add(toolMessage);
                // Финализация: результат уже добавлен в разговор и получил стабильный ID —
                // инструмент «привязывает» себя к своему сообщению (артефакты в msg_<id> и т.п.).
                // Раньше это был костыль: load_image клал файлы в placeholder msg_0, а мы
                // переносили их сюда. Теперь инструмент сам знает свой чат и ID сообщения.
                if (execution.Tool is not null)
                {
                    await execution.Tool.FinalizeAsync(toolContext, toolMessage.Id, cancellationToken);
                }
                // Авто-прикрепление файлов (динамические тулы MCP/QCP, у которых нет
                // AgentTool/FinalizeAsync): рендеры/бинари прикрепляем к tool-сообщению,
                // чтобы модель видела их в следующем рендере (как скриншоты browser).
                if (execution.AttachmentPaths is { Count: > 0 } paths && sessionDir is not null)
                {
                    try
                    {
                        var metaStore = new QwenPlayground.Core.Sessions.MessageMetaStore(sessionDir);
                        foreach (var p in paths)
                        {
                            if (!System.IO.File.Exists(p))
                                continue;
                            if (MessageMetaStore.IsImageArtifact(p))
                            {
                                // Картинка → multimodal_data (модель увидит её визуально).
                                metaStore.AddArtifact(toolMessage.Id, p);
                            }
                            else
                            {
                                // Не-картинка (txt/glb/obj/stl/...): нельзя слать в multimodal_data —
                                // vision-сервер упадёт ("image could not be read"). Путь уже на диске;
                                // делаем его явным в тексте, чтобы модель могла прочитать файл тулом.
                                if (!toolMessage.Content.Contains(p, StringComparison.Ordinal))
                                    toolMessage.Content += $"\n<attachment path=\"{p}\">";
                            }
                        }
                    }
                    catch
                    {
                        // Non-critical: если прикрепление не удалось, в тексте есть пути.
                    }
                }
                // Автокаппинг: большой tool-вывод → полный в attachments/ сообщения, в
                // сообщении остаётся превью + <attachment>. Контекст не раздувается, данные
                // не теряются (read_file чтобы увидеть весь вывод). read_file не каппим:
                // копия неизменяемого файла бессмысленна, а кап для него делает сам тул.
                CapToolOutput(toolMessage, execution.Text, sessionDir, call.Name);
                yield return new ToolCallFinishedEvent(call.Name, toolMessage.Content, toolMessage);

                // Мелкая починка (B): сбрасываем счётчик самопроверки только если sanity_check
                // действительно выполнился (не `Error:` от ToolRegistry — не разрешён/не найден/сбой).
                if (call.Name == "sanity_check"
                    && !execution.Text.StartsWith("Error:", StringComparison.Ordinal))
                {
                    iterationsSinceSanity = 0;
                }

                if (File.Exists(SelfBuildPaths.RestartRequestFile))
                {
                    yield return new RestartPendingEvent();
                    yield break;
                }
            }
        }

        // Добрались сюда только если лимит итераций был задан и исчерпан (бесконечный цикл
        // завершается только через yield break выше).
        if (maxIterations > 0)
        {
            yield return new AgentErrorEvent($"reached iteration limit ({maxIterations})");
        }
    }

    /// <summary>
    /// Автокаппинг tool-вывода: если текст больше порога (8 КБ), полный вывод сохраняется в
    /// attachments/ папки артефактов сообщения, а в сообщении остаётся превью (~2 КБ, по
    /// границе строки) + тег &lt;attachment path&gt;. Контекст не раздувается, данные не
    /// теряются (read_file чтобы увидеть весь вывод). Никогда не бросает: сбой каппинга не
    /// ломает ход — вывод остаётся как есть.
    /// </summary>
    private static void CapToolOutput(ChatMessage toolMessage, string text, string? sessionDir, string toolName)
    {
        // read_file — исключение: его вывод это сам файл проекта (или его диапазон), и
        // копия в attachments/ не даёт ничего — файл и так на диске. Кап для больших
        // файлов решает сам read_file: отказ с размером и просьбой указать offset/limit.
        if (toolName == "read_file")
        {
            return;
        }
        const int threshold = 8 * 1024;
        if (text.Length <= threshold || string.IsNullOrWhiteSpace(sessionDir))
        {
            return;
        }
        try
        {
            var store = new MessageMetaStore(sessionDir);
            // Абсолютный путь: маркер перистируется в сообщении и должен резолвиться
            // независимо от рабочей папки сессии (set_session_root не ломает старые
            // сообщения). ResolvePath принимает абсолютные пути как есть.
            var full = store.AddTextArtifact(toolMessage.Id, "output.txt", text);
            const int preview = 2 * 1024;
            var cut = Math.Min(preview, text.Length);
            var lastNewline = text.LastIndexOf('\n', cut);
            if (lastNewline > preview / 2)
            {
                cut = lastNewline;
            }
            var lines = text.Split('\n').Length;
            toolMessage.Content = text[..cut]
                + $"\n\n[Output truncated — full ({text.Length / 1024}KB, {lines} lines) attached.]"
                + $"\n<attachment path=\"{full}\">";
            DiagnosticsLog.Log($"AgentLoop: tool output capped (msg {toolMessage.Id}, {text.Length} chars → {full})");
        }
        catch (Exception exception)
        {
            DiagnosticsLog.Log($"AgentLoop: tool output capping failed (msg {toolMessage.Id}): {exception.Message}");
        }
    }
}
