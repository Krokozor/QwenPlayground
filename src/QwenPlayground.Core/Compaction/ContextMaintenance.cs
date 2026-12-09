using System.IO;
using QwenPlayground.Core.Agent;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Compaction;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.Memory;
using QwenPlayground.Core.SelfBuild;
using QwenPlayground.Core.Sessions;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.Core.Compaction;

/// <summary>
/// Сжатие контекста и обслуживание бюджета (домен, вытащенный из MainViewModel):
/// бэкап сессии → слоистый конвейер L1/L2/L3 (per-session, sessions/<id>/layers.json) →
/// извлечение долговременных фактов в memories/ (main).
///
/// Граница компакции — на серверных счётчиках: точные токены сообщений из якорей
/// Generation.PromptTokens + точный размер следующего промпта (бюджет-гварда, /tokenize);
/// без счётчиков (свежая сессия / сервер недоступен) — оценка chars/4.
///
/// FSM-контракт: ручной вызов сам переводит Idle → Compacting и вернёт Idle;
/// авто-вызов (бюджет-гварда) не трогает FSM — цикл остаётся в Generating.
/// Ошибки сжатия наружу не бросаются — уходят в статус (бэкап уже снят, история цела).
/// Ручная компакция во время Generating не блокирует цикл, а ставится в очередь флагом.
///
/// Два режима ручной компакции: «сжать» (хвост по keepRatio, остальное — в слои) и
/// «суммаризовать весь контекст» (вся история после system → слои, в чате остаётся
/// только system-промпт) — тот же конвейер, разница только в границе.
/// </summary>
public sealed class ContextMaintenance
{
    /// <summary>Канал обратной связи с чатом: статус-строка, флаг «занят», сохранение разговора (вид перестраивается событием ChatLog.Changed).</summary>
    public sealed record Ui(Action<string> SetStatus, Action<bool> SetGenerating, Action Save);

    private readonly ChatLog _conversation;
    private readonly ChatStateMachine _chat;
    private readonly CompactionPreview _preview;
    private readonly Func<string, string?, Action<string>?, CancellationToken, Task<string?>> _completeStructured;
    private readonly MemoryLayerStore _layers;
    private readonly Func<string, MemoryLayerStore> _layerStoreFactory;
    private readonly MemorySurfacer _surfacer;
    private readonly Func<CancellationToken, Task<int>> _countNextTokens;
    private readonly Func<Task<int>> _effectiveSize;
    private readonly Func<string> _currentSessionId;
    private readonly ContextBackupStore _backups;
    private readonly Func<MemoryStore> _storeFactory;
    private readonly Ui _ui;
    // Служебный хук после успешной компакции: MainViewModel снимает неиспользуемые полки
    // (бесплатно — компакция и так пересобирает промпт). null в тестах.
    private readonly Action? _onCompacted;

    private bool _requested; // ручная компакция, запрошенная во время Generating
    private bool _requestedFull; // ...и это был полный режим (суммаризация всего контекста)

    public ContextMaintenance(
        ChatLog conversation,
        ChatStateMachine chat,
        CompactionPreview preview,
        Func<string, string?, Action<string>?, CancellationToken, Task<string?>> completeStructured,
        MemoryLayerStore layers,
        MemorySurfacer surfacer,
        Func<CancellationToken, Task<int>> countNextTokens,
        Func<Task<int>> effectiveSize,
        Func<string> currentSessionId,
        ContextBackupStore backups,
        Ui ui,
        Func<MemoryStore>? storeFactory = null,
        Func<string, MemoryLayerStore>? layerStoreFactory = null,
        Action? onCompacted = null)
    {
        _conversation = conversation;
        _chat = chat;
        _preview = preview;
        _completeStructured = completeStructured;
        _layers = layers;
        _surfacer = surfacer;
        _countNextTokens = countNextTokens;
        _effectiveSize = effectiveSize;
        _currentSessionId = currentSessionId;
        _backups = backups;
        _ui = ui;
        // Шов для тестов: в приложении — реальное хранилище memories/.
        _storeFactory = storeFactory ?? (() => new MemoryStore());
        // Per-session store слоёв: sessions/<id>/ (у main — sessions/main).
        _layerStoreFactory = layerStoreFactory ??
            (id => new MemoryLayerStore(Path.Combine(SelfBuildPaths.WorkspaceRoot, "sessions", id)));
        _onCompacted = onCompacted;
    }

    /// <summary>
    /// Бюджет-проверка перед следующим ходом: точный размер промпта у сервера против окна
    /// (с резервом на ответ). Не влезает ИЛИ пользователь просил сжатие во время генерации — сжимаем.
    /// Ошибка подсчёта бросается наверх: ход не должен начинаться вслепую.
    /// </summary>
    public async Task EnsureBudgetAsync(CancellationToken cancellationToken)
    {
        var effective = await _effectiveSize();
        var estimated = await _countNextTokens(cancellationToken);
        var exceeded = effective - estimated <
                       AppSettings.Get().MaxTokens + ContextCompactor.CompactionReserveTokens;
        var compact = exceeded || _requested;
        var requestedFull = _requestedFull;
        _requested = false;
        _requestedFull = false;
        if (compact)
        {
            // Точный размер следующего промпта уже посчитан гвардой — передаём:
            // граница компакции строится на серверных счётчиках (см. MessageTokenWeights).
            // requestedFull — режим ручной компакции, запрошенной во время Generating:
            // бюджет-переполнение (exceeded) всегда частичное, полный — только по просьбе.
            await RunAsync(fromAgentLoop: true, full: requestedFull, nextPromptTokens: estimated, cancellationToken);
            // Компакция изменила разговор — кэш /tokenize устарел (счёт ДО компактации).
            // Без пересчёта state-блок этой же итерации покажет до-компакционное значение
            // (баг 2026-11-05: 262144/262144 вместо ~144k на первом ходу после компактации).
            // Пересчитываем точный размер следующего промпта: state-блок увидит свежий счёт.
            try
            {
                await _countNextTokens(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Сервер недоступен — не критично: state-блок покажет последний счёт,
                // гварда следующей итерации пересчитает.
                DiagnosticsLog.Log($"compaction: post-compact recount unavailable: {exception.Message}");
            }
        }
    }

    /// <summary>Ручная компакция из UI (хвост по keepRatio, остальное — в слои).</summary>
    public async Task CompactFromUiAsync() => await RunAsync(fromAgentLoop: false, full: false, nextPromptTokens: null, CancellationToken.None);

    /// <summary>
    /// Ручная «суммаризовать весь контекст» из UI: тот же конвейер слоёв L1/L2/L3, но
    /// граница — конец чата (весь разговор после system уходит в слои, в чате остаётся
    /// только system-промпт). Побег из лупа: почти новая сессия, но с памятью.
    /// </summary>
    public async Task CompactAllFromUiAsync() => await RunAsync(fromAgentLoop: false, full: true, nextPromptTokens: null, CancellationToken.None);

    /// <summary>
    /// Принудительная компакция: сервер сказал 400 «промпт не влезает» (ContextOverflowException)
    /// — оценка бюджета (image-токены по ImageTokensMax) оказалась занизленной. Сжимаем
    /// без решения «нужно ли» (правда — у сервера) и повторяем ход. FSM не трогаем
    /// (от fromAgentLoop: true) — ход остаётся в Generating, как и при авто-компакции гварды.
    /// </summary>
    public Task ForceCompactAsync(CancellationToken cancellationToken)
    {
        DiagnosticsLog.Log("compaction: FORCED (server 400 context overflow)");
        return RunAsync(fromAgentLoop: true, full: false, nextPromptTokens: null, cancellationToken, throwOnFailure: true);
    }

    private async Task RunAsync(bool fromAgentLoop, bool full, int? nextPromptTokens,
        CancellationToken cancellationToken, bool throwOnFailure = false)
    {
        DiagnosticsLog.Log($"compaction: begin (fromAgentLoop={fromAgentLoop}, full={full}, messages={_conversation.Count})");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Ручная компакция: если мы в Generating — ставим флаг, а не блокируем цикл.
        // Проверяем ДО счёта: в Generating точный промпт всё ещё меняется, считать зря.
        // Режим (partial/full) запоминается: гварда выполнит сжатие между итерациями.
        if (!fromAgentLoop && _chat.Current == ChatState.Generating)
        {
            _requested = true;
            _requestedFull = full;
            _ui.SetStatus(full
                ? "суммаризация всего контекста запрошена — выполнится между итерациями"
                : "компакция запрошена — выполнится между итерациями");
            return;
        }

        var segmentStart = _conversation.Count > 0 && _conversation[0].Role == ChatRole.System ? 1 : 0;
        int boundary;
        if (full)
        {
            // «Суммаризовать весь контекст»: вся история после system → слои,
            // в чате остаётся только system-промпт (слои инжектятся в него).
            // Счётчиков не нужно: граница фиксирована (конец чата).
            boundary = _conversation.Count;
        }
        else
        {
            var effective = await _effectiveSize();
            var keepRatio = ParseKeepRatio(AppSettings.Get().CompactKeepRatio);
            if (nextPromptTokens is null)
            {
                // Ручная: точный следующий промпт через серверный счётчик (/tokenize).
                // Сервер недоступен — не блокируем ручное сжатие, граница по chars/4.
                try
                {
                    nextPromptTokens = await _countNextTokens(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    DiagnosticsLog.Log($"compaction: exact next prompt unavailable: {exception.Message}");
                }
            }
            var weights = nextPromptTokens is { } exact
                ? MessageTokenWeights.Compute(_conversation, exact)
                : null;
            boundary = ContextCompactor.FindCompactionBoundary(_conversation, keepRatio, effective, weights);
        }
        if (boundary <= segmentStart)
        {
            _ui.SetStatus("нечего сжимать");
            DiagnosticsLog.Log($"compaction: nothing to compact ({sw.ElapsedMilliseconds}ms)");
            return;
        }
        _surfacer.Clear(); // всплывшие воспоминания выпадают из контекста на суммаризации

        if (fromAgentLoop)
        {
            // Вызов из contextBudgetGuard: FSM остаётся в Generating (цикл продолжается).
            _ui.SetStatus("авто-компакция между итерациями...");
        }
        else
        {
            _chat.Transition(ChatState.Compacting);
            _ui.SetGenerating(true);
            _ui.SetStatus(full ? "суммаризация всего контекста..." : "сжатие контекста...");
        }
        try
        {
            // Точка отката: без бэкапа не сжимаем (восстановление = Restore папки/файла сессии).
            var backup = _backups.Save(_currentSessionId());
            _ui.SetStatus($"бэкап: {Path.GetFileName(backup)}; сжатие...");
            _preview.Begin();

            // Обе ветки — конвейер слоёв L1/L2/L3 (per-session, sessions/<id>/layers.json).
            // main — полный режим (валидации → факты в memories/ + diary); не-main — lite (ядро
            // ротации, без валидаций: горизонт задач короче, лёгкие потери допустимы).
            await CompactLayersAsync(boundary, full, isMain: _currentSessionId() == MainAgent.SessionId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _ui.SetStatus($"ошибка сжатия: {exception.Message}");
            DiagnosticsLog.Log($"compaction: FAILED ({sw.ElapsedMilliseconds}ms): {exception.Message}");
            if (throwOnFailure)
            {
                throw;
            }
        }
        finally
        {
            _preview.End();
            DiagnosticsLog.Log($"compaction: done ({sw.ElapsedMilliseconds}ms, boundary={boundary})");
            // FSM: ручная — Compacting → Idle; авто не переводил FSM (цикл в Generating) —
            // guard не срабатывает. Сначала FSM, потом SetGenerating(false): уведомление
            // CanExecuteChanged должно стрельнуть, когда IsBusy уже false, иначе кнопка
            // отката останется серой.
            if (_chat.Current == ChatState.Compacting)
            {
                _chat.Transition(fromAgentLoop ? ChatState.Generating : ChatState.Idle);
                _ui.SetGenerating(false);
            }
        }
    }

    /// <summary>
    /// Компакция через конвейер слоёв L1/L2/L3 (per-session, sessions/<id>/layers.json): сжатый сегмент
    /// → новый L3, старый L3 → L2, L1+L2 → новый L1. main — полный режим (валидации → факты в memories/
    /// + diary); не-main — lite (без валидаций/фактов/diary: горизонт задач короче, лёгкие потери
    /// допустимы). Слои инжектятся в системный промпт сессии (см. MainViewModel.ResolveSystemPrompt).
    /// </summary>
    private async Task CompactLayersAsync(int boundary, bool full, bool isMain, CancellationToken cancellationToken)
    {
        _surfacer.Clear(); // всплывшие воспоминания выпадают из контекста на суммаризации
        var segmentStart = _conversation.Count > 0 && _conversation[0].Role == ChatRole.System ? 1 : 0;
        var segment = _conversation.CopyRange(segmentStart, Math.Max(0, boundary - segmentStart));
        var transcript = ContextCompactor.BuildTranscript(segment, segment.Count);

        var store = StoreFor(_currentSessionId());
        var result = await MemoryLayerPipeline.RunAsync(store.Load(), transcript, CompleteForPipelineAsync,
            onStage: BeginStage, cancellationToken, validate: isMain);

        // Без критичных шагов ротация потеряла бы содержимое — компакция прерывается (бэкап уже снят).
        if (!result.MergeSucceeded || !result.SegmentSucceeded)
        {
            throw new InvalidOperationException(
                "слоистый конвейер не смог: merge=" + (result.MergeSucceeded ? "ok" : "fail") +
                ", сегмент=" + (result.SegmentSucceeded ? "ok" : "fail"));
        }

        store.Save(result.Next);
        var savedFacts = 0;
        if (isMain)
        {
            // Утерянные факты валидаций → memories/ + diary (main-надстройка, не для lite).
            foreach (var fact in result.Facts.Take(MemoryExtractor.MaxFacts))
            {
                await SaveMemoryClassifiedAsync(fact, source: "compaction");
                savedFacts++;
            }
            new DiaryStore().Append(result.Next.L3);
        }

        // Ранняя часть (до границы) ушла в слои — удаляем её, оставляя system + хвост после
        // границы. ID удалённых сообщений не переиспользуются — счётчик в логе.
        _conversation.TrimCompactedPrefix(boundary);
        _ui.Save();

        // Авто-выключение неиспользуемых полок: в оставшемся контексте (после сжатия) ни одного
        // ToolCall из инструментов группы → снимаем. Бесплатно: компакция и так пересобирает
        // промпт, деактивация батчится с неизбежным rebuild'ом.
        try
        {
            _onCompacted?.Invoke();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"[shelf] авто-выключение после компакции: {exception.Message}");
        }

        // Статус репортит реально СОХРАНЁННЫЕ факты (кап Take(MaxFacts)), а не всё,
        // что модель вернула: раньше +{Facts.Count} завышал число при переполнении капа.
        // Полный режим: весь контекст ушёл в слои, чат очищен (остался system).
        _ui.SetStatus(isMain
            ? (full
                ? $"контекст суммаризован: {boundary} сообщ. → слои, +{savedFacts} в память"
                : $"контекст сжат: {boundary} сообщ. → L3, +{savedFacts} в память")
            : (full
                ? $"контекст суммаризован: {boundary} сообщ. → слои (L3)"
                : $"контекст сжат: {boundary} сообщ. → слои (L3)"));
    }

    /// <summary>Store слоёв сессии: main — общий (разделён с InjectedIdentity), не-main — per-session.</summary>
    private MemoryLayerStore StoreFor(string sessionId) =>
        sessionId == MainAgent.SessionId ? _layers : _layerStoreFactory(sessionId);

    /// <summary>Один изолированный LLM-вызов конвейера: результат возвращается через submit_result.</summary>
    private async Task<string> CompleteForPipelineAsync(string userContent, CancellationToken cancellationToken)
    {
        var result = await _completeStructured(
            userContent, null, chunk => _preview.Append(chunk), cancellationToken);
        _preview.Flush();

        // Тихий FallbackContent не используем: модель должна вызвать submit_result; если не вызвала —
        // бросаем, TryCompleteAsync поймает и пометит шаг проваленным (без молчаливого мусора).
        return result ?? throw new InvalidOperationException("модель не вызвала submit_result");
    }

    /// <summary>
    /// Сохраняет факт в память и классифицирует пробой компаньон-модели (категория + вайб).
    /// Best-effort: упало — факт остаётся без слоёв, реколл подтянет его по тексту.
    /// </summary>
    private async Task SaveMemoryClassifiedAsync(string content, string source)
    {
        var store = _storeFactory();
        var item = store.Add(content, source: source);
        await MemoryClassifier.EnrichAsync(
            item, AppSettings.Get().CompanionEndpoint, cancellationToken: CancellationToken.None);
        if (item.HasSemanticLayers)
        {
            store.Update(item);
        }
    }

    /// <summary>Доля хвоста для компакции: строка из настроек, допускает запятую как разделитель.</summary>
    private static double ParseKeepRatio(string? value)
    {
        if (double.TryParse((value ?? string.Empty).Trim().Replace(',', '.'),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result)
            && result > 0 && result < 1)
        {
            return result;
        }
        return ContextCompactor.DefaultKeepRatio;
    }

    /// <summary>Очередной этап конвейера: заголовок-разделитель в превью + подпись в статусе.</summary>
    private void BeginStage(string stage)
    {
        DiagnosticsLog.Log($"compaction: stage '{stage}' begin");
        _preview.NewStage(stage);
        _ui.SetStatus("сжатие: " + stage + "...");
    }
}
