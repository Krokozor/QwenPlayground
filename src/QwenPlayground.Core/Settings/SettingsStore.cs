using System.Text.Json.Serialization;
using QwenPlayground.Core.Mail;
using QwenPlayground.Core.Mcp;
using QwenPlayground.Core.Qcp;
using QwenPlayground.Core.SelfBuild;
using QwenPlayground.Core.Templates;

namespace QwenPlayground.Core.Settings;

/// <summary>
/// Настройки приложения (chat-профиль + сервисные адреса + расписание агента).
/// Живут в SettingsStore&lt;AppSettings&gt; — читайте в точке использования:
/// <c>AppSettings.Get().Endpoint</c>, а не через параметры сигнатур.
/// Поля-строки для чисел (Temperature/TopP/...) — сознательно: UI биндит TextBox'ы,
/// парсинг с дефолтами при мусоре делает <see cref="GenerationOptionsExtensions"/>.
/// </summary>
[SettingsFile("settings.json")]
public sealed class AppSettings
{
    /// <summary>Глобальный доступ (паттерн NekoBot). Первый вызов читает settings.json.</summary>
    public static AppSettings Get() => SettingsStore<AppSettings>.Get();

    /// <summary>Сохранить текущий экземпляр атомарно.</summary>
    public static void Save() => SettingsStore<AppSettings>.Save();

    /// <summary>
    /// Write-through: атомарно применить мутацию к живому экземпляру и сохранить на диск.
    /// Правка только файла не подействует на работающий процесс — живой экземпляр источник
    /// правды, поэтому мутация и запись идут одним действием.
    /// </summary>
    public static void Update(Action<AppSettings> mutate) => SettingsStore<AppSettings>.Update(mutate);

    /// <summary>
    /// Доступна ли компаньон-модель (агент на соседнем компьютере) для проб — единый источник
    /// правды для опциональности фичи. Нужно И тумблер CompanionEnabled (вкл), И непустой адрес.
    /// Выкл/пусто = пробы (классификация/дедуп/sanity/rerank) не летят, память работает по тексту.
    /// </summary>
    public static bool CompanionConfigured =>
        Get().CompanionEnabled && !string.IsNullOrWhiteSpace(Get().CompanionEndpoint);

    /// <summary>
    /// Мастер-переключатель памяти агента (вручную, независимо от корректности остальных настроек).
    /// Выкл = нет реколла (post-turn/live), всплывших фактов в state-блоке, нага и фоновой
    /// векторизации; тулы memory_* скрыты из промпта (модель не может их вызвать). Ручная вкладка
    /// «Память» остаётся доступной для инспекции фактов на диске. Дефолт true — поведение не меняется.
    /// </summary>
    public bool MemoryEnabled { get; set; } = true;

    public string Endpoint { get; set; } = "http://127.0.0.1:5001";

    /// <summary>
    /// Адрес pigeon-сервера (docs/MESSANGER.md). Пусто — pigeon не используется.
    /// При старте: если задан и у текущей сессии есть pigeon.json — авто-подключение.
    /// Само подключение делает тул pigeon_connect (адрес передаётся туда же).
    /// </summary>
    public string PigeonEndpoint { get; set; } = "";
    public int MaxTokens { get; set; } = 2048;
    public int ContextSize { get; set; } = 32768;
    public string ProjectRoot { get; set; } = Path.Combine(SelfBuildPaths.WorkspaceRoot, "Sandbox");
    /// <summary>Дополнительные рабочие папки (агент может работать и с ними, помимо своего корня).</summary>
    public List<string> AdditionalWorkspaces { get; set; } = new();
    /// <summary>Усилие размышления (эталонные строки из assets/chat_template.jinja): XHigh / Medium / Low.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReasoningEffort ReasoningEffort { get; set; } = ReasoningEffort.XHigh;
    /// <summary>
    /// Формат чата — управляет рендером/парсингом разметки (см. <see cref="Templates.ChatFormat"/>):
    /// "qwen38" (дефолт, обратная совместимость) / "qwen4". Переключение ручное: значение маппится
    /// через ChatFormat.FromName (неизвестное → qwen38). Эталон разметки — assets/chat_template_qwen38.jinja
    /// / assets/chat_template_qwen40.jinja.
    /// </summary>
    public string ChatFormat { get; set; } = "qwen38";
    /// <summary>
    /// Маркеры state-блока (префилл статуса в think). Канонический дефолт — &lt;state&gt;/&lt;/state&gt;.
    /// Можно переименовать для моделей, которые плохо реагируют на конкретную строку/токен
    /// (например Qwen4-35B-A3B сильнее триггерится на &lt;/state&gt;). Рендер, парсинг и шаблон
    /// используют эти значения; при смене старые сообщения с каноническими тегами всё равно читаются.
    /// </summary>
    public string StateBlockStart { get; set; } = "<state>";
    public string StateBlockEnd { get; set; } = "</state>";
    /// <summary>Автономные пробуждения main-агента: расписание + wake-сигналы из wake/.</summary>
    public bool HeartbeatEnabled { get; set; } = true;
    public int HeartbeatIntervalMinutes { get; set; } = 30;
    /// <summary>
    /// Как heartbeat будит чат (решение владельца, 2026-10-22):
    /// "state_field" (дефолт) — причина в state-блоке (поле heartbeat=), ход — собственный
    /// assistant-ход агента, БЕЗ user-сообщения (честнее: пользователь ничего не говорил);
    /// "user_message" — прежний путь (heartbeat-промпт как user-сообщение). Fallback на
    /// user_message, если state-блок сессии выключен (причине тогда некуда деться).
    /// </summary>
    public string HeartbeatMode { get; set; } = "state_field";
    /// <summary>Доля недавних сообщений, которую компактация сохраняет дословно (0–1).</summary>
    public string CompactKeepRatio { get; set; } = "0.5";
    /// <summary>
    /// Оценка токенов ОДНОЙ картинки для бюджет-гварды (консервативный максимум).
    /// /tokenize считает только текст (медиа-маркер как текст), а сервер заменяет каждый
    /// маркер на N image-токенов — N зависит от флага --image-max-tokens сервера, который
    /// llama.cpp НЕ экспозирует через API (проверено: /props, extra-API). Гварда добавляет
    /// (число маркеров в следующем промпте) × это значение к серверному счёту.
    /// Настрой под свой сервер: типичный Qwen-VL 256–512 (медиана ~400); если сервер
    /// поднят с завышенным --image-max-tokens (например 2048 «для лучшего зрения») —
    /// впиши его, иначе страховка (400 → компакция, см. ContextOverflowException)
    /// сработает, но с платой за выбросленный vision-encoding.
    /// </summary>
    public int ImageTokensMax { get; set; } = 512;
    /// <summary>
    /// Компаньон-модель для логит-проб (отдельная машина — не трогает наш KV-кеш). ОПЦИОНАЛЬНО:
    /// пусто = фича выключена (пробы не летят, память работает по тексту). Дефолт пусто — для
    /// open-source не зашиваем адрес чужой LAN-машины; владелец задаёт свой в Настройках.
    /// </summary>
    public string CompanionEndpoint { get; set; } = string.Empty;
    /// <summary>
    /// Использовать ли companion-модель для проб (классификация/дедуп/rerank/sanity) — тумблер
    /// рядом с адресом в Настройках. Выкл = пробы НЕ летят (память по тексту, sanity без пробы),
    /// но адрес CompanionEndpoint СОХРАНЯЕТСЯ — вкл обратно в один клик. Отдельно от MemoryEnabled
    /// (мастер памяти) и от пустого адреса: владелец держит модель настроенной, но временно не
    /// даёт агенту её грузить (модель нужна самому). Дефолт true — поведение не меняется.
    /// </summary>
    public bool CompanionEnabled { get; set; } = true;
    public string Temperature { get; set; } = "0.7";
    public string TopP { get; set; } = "0.8";
    public string TopK { get; set; } = "20";
    public string MinP { get; set; } = "0";
    public string RepeatPenalty { get; set; } = "1.05";
    public string Seed { get; set; } = string.Empty;
    /// <summary>Жёсткий потолок итераций агентного цикла. 0 = без лимита (бесконечно).</summary>
    public int MaxIterations { get; set; } = 50;
    /// <summary>Шагов без самопроверки до nag'а sanity_check. 0 = отключено.</summary>
    public int SanityCheckInterval { get; set; } = 20;
    /// <summary>
    /// Формат вывода тулов «интуиции» (intuition_choice/rating/vibe):
    /// "compact" — всё в одну строку (минимум токенов);
    /// "lines" — каждый пункт распределения с новой строки (читабельно);
    /// "lines+bars" — то же + визуальный индикатор размера (10 ячеек: ======----).
    /// Дефолт "lines": переносы почти бесплатны по токенам, а читают и агент, и владелец.
    /// </summary>
    public string IntuitionFormat { get; set; } = "lines";
    /// <summary>
    /// Тестовая настройка (НЕ показывается в UI): debug-дамп пробы «интуиции»
    /// (все позиции, codepoint'ы, окна с реконструкцией) в конце ответа тула.
    /// Переключается инструментом set_setting (IntuitionDebugDump=true/false).
    /// </summary>
    public bool IntuitionDebugDump { get; set; } = false;
    /// <summary>
    /// Пуш на GitHub при самосборке (rebuild_self): git push уже закоммиченных коммитов после
    /// успешного билда. По умолчанию ВЫКЛ — коммиты и пуши делает владелец/агент явно.
    /// </summary>
    public bool PushOnRebuild { get; set; } = false;
    /// <summary>
    /// Куда пушить при PushOnRebuild (URL или remote). Пусто — пуш в текущий upstream (origin).
    /// Для форков: укажите URL своего форка — rebuild_self будет пушить туда, не трогая origin.
    /// </summary>
    public string PushRepo { get; set; } = string.Empty;
    /// <summary>Последняя открытая сессия — восстанавливается при старте (иначе main-агент).</summary>
    public string? LastSessionId { get; set; }

    /// <summary>
    /// KV-якорь при спавне субагентов: save/restore KV-кеша main-агента в
    /// sessions/&lt;id&gt;-kv.bin вокруг синхронного хода субагента (см. SubagentSpawner).
    /// Выкл — субагент работает без якоря (возврат main'а может стоить пере-евалюации
    /// контекста). Выключать при нехватке места на диске (снапшот ~320 КБ/токен) или
    /// при копировании папки проекта (якорь — гигабайты рядом с сессиями). Дефолт true.
    /// </summary>
    public bool KvCacheEnabled { get; set; } = true;

    /// <summary>
    /// Авто-активация полки Subagents при спавне субагента (2026-11-27): spawn_subagent
    /// сам открывает полку погонщика (subagent_send/status/read/continue/todo), чтобы
    /// инструменты управления были в промпте сразу. Выкл — полку активируешь явным
    /// activate_shelf. Дефолт true (решил делегировать — набор сам появился).
    /// </summary>
    public bool SubagentShelfAutoActivate { get; set; } = true;

    /// <summary>
    /// Хранить ли полный рендеренный промпт каждого хода в истории (Generation.Prompt в chat.json).
    /// По умолчанию ВЫКЛ: промпт — копия растущего чата на каждое сообщение, раздувает файл
    /// до десятков МБ. Вкл — кнопка «промпт» у assistant-сообщений показывает точный промпт +
    /// сырой вывод (диагностика форматирования/поведения). Старые сессии с сохранённым промптом
    /// работают без изменений (обратная совместимость): кнопка появляется, где промпт есть.
    /// </summary>
    public bool SaveGenerationPrompts { get; set; } = false;

    /// <summary>
    /// Трафик-лог: полный промпт+вывод каждой итерации каждого агента в
    /// logs/traffic-YYYYMMDD.log. По умолчанию ВКЛ (историческое поведение).
    /// Выкл — экономия диска на длинных прогонах (десятки МБ в день). Потолок дневного
    /// файла — 500 МБ (см. <see cref="QwenPlayground.Core.Inference.TrafficLog"/>).
    /// </summary>
    public bool TrafficLogEnabled { get; set; } = true;

    /// <summary>
    /// YOLO-режим: авто-разрешение «опасных» shell-команд без карточки подтверждения.
    /// По умолчанию ВЫКЛ. Список опасных паттернов — подсказка, а не граница
    /// безопасности (см. ShellTool), поэтому YOLO — честное расширение: подтверждение —
    /// вежливость пользователю, а не файрвол; режим для длинных автономных прогонов.
    /// Каждое авто-разрешение записывается в events-лог (AppEventLog) — аудит обязателен.
    /// </summary>
    public bool YoloMode { get; set; } = false;

    /// <summary>
    /// Фокусировать окно приложения, когда агент требует решения (карточка подтверждения
    /// появилась): Activate + мигание в панели задач. По умолчанию ВКЛ — карточка не
    /// спавнит окно, и без внимания пользователь может не заметить, что его ждут.
    /// </summary>
    public bool FocusOnConfirmation { get; set; } = true;

    // ── Память / надмозг ─────────────────────────────────────────────────────────────

    /// <summary>Фактов без слоёв, обогащаемых за один heartbeat-проход классификатора.</summary>
    public int MemoryFlushBudget { get; set; } = 2;
    /// <summary>Проб пар за один проход сканера дубликатов.</summary>
    public int MemoryScanProbeBudget { get; set; } = 4;
    /// <summary>Сколько повторных попаданий нужно, чтобы факт вышел в state-блок (правило стабильности).</summary>
    public int MemorySurfacingThreshold { get; set; } = 2;
    /// <summary>Минимум «токенов» (chars/4) натекшего стрима между live-реколлами.</summary>
    public int MemoryLiveRecallMinTokens { get; set; } = 400;
    /// <summary>Пауза между live-реколлами, секунд.</summary>
    public int MemoryLiveRecallIntervalSec { get; set; } = 10;
    /// <summary>
    /// Напоминать ли агенту про дедуп памяти (доставляется `note=memory:...` в state-блоке, не `mem_nag=`). Дефолт false —
    /// владелец работает с дубликатами сам; вкл, если хочется, чтобы модель периодически
    /// чистила память сама. Интервал — <see cref="MemoryNagIntervalRenders"/>.
    /// </summary>
    public bool MemoryNagEnabled { get; set; } = false;
    /// <summary>Рендеров без memory_* до nag'а про менеджмент памяти (когда включён).</summary>
    public int MemoryNagIntervalRenders { get; set; } = 15;
    /// <summary>Сколько фактов возвращает реколл (Top-X до rerank'а).</summary>
    public int RecallTopX { get; set; } = 3;
    /// <summary>Порог релевантности реколла (0..1).</summary>
    public double RecallMinScore { get; set; } = 0.12;
    /// <summary>Балл цифры классификатора, выше которого пара уверенно «похожа».</summary>
    public double SimilaritySimilarMin { get; set; } = 6.0;
    /// <summary>Балл, ниже которого пара уверенно «не похожа».</summary>
    public double SimilarityDistinctMax { get; set; } = 3.0;
    /// <summary>Энтропия распределения цифры выше этой границы → классификатор не уверен.</summary>
    public double SimilarityConfidentMaxEntropy { get; set; } = 1.0;

    // ── Память: параметры проб и скоринга (ранее хардкод в Core) ─────────────────────

    /// <summary>Бюджет токенов вектора диалога (DialogueWindow).</summary>
    public int MemoryDialogueBudgetTokens { get; set; } = 10_000;
    /// <summary>Максимум сообщений в векторе диалога.</summary>
    public int MemoryDialogueMaxMessages { get; set; } = 12;
    /// <summary>Позиций логитов на пробу классификации (nProbs).</summary>
    public int MemoryClassifyNProbs { get; set; } = 52;
    /// <summary>Токенов генерации на пробу классификации (nPredict).</summary>
    public int MemoryClassifyNPredict { get; set; } = 16;
    /// <summary>Позиций логитов на пробу rerank (nProbs).</summary>
    public int MemoryRerankNProbs { get; set; } = 52;
    /// <summary>Токенов генерации на пробу rerank (nPredict).</summary>
    public int MemoryRerankNPredict { get; set; } = 12;
    /// <summary>Максимум кандидатов в SecondPass (rerank).</summary>
    public int MemoryRerankMaxCandidates { get; set; } = 25;
    /// <summary>Длина примера факта в промпте rerank.</summary>
    public int MemoryRerankCandidateContentLength { get; set; } = 200;
    /// <summary>Вес категорий в semantic overlap (0..1, сумма с EmojiWeight = 1).</summary>
    public double MemoryCategoryWeight { get; set; } = 0.7;
    /// <summary>Вес эмодзи в semantic overlap (0..1, сумма с CategoryWeight = 1).</summary>
    public double MemoryEmojiWeight { get; set; } = 0.3;
    /// <summary>Фактов, извлекаемых за одну компакцию.</summary>
    public int MemoryMaxFactsPerCompaction { get; set; } = 5;
    /// <summary>Максимальная длина записи дневника (diary.md).</summary>
    public int MemoryDiaryMaxEntryLength { get; set; } = 3000;

    /// <summary>
    /// Показывать ли оверлей-курсор Qwen на экране при работе desktop-инструментов.
    /// Отключить, если курсор мешает. Нарисованный курсор на скриншотах (для агента)
    /// работает независимо от этой настройки.
    /// </summary>
    public bool DesktopCursorOverlay { get; set; } = true;

    /// <summary>
    /// Режим диагностики: детальный лог в logs/diag-YYYYMMDD.log (итерации цикла,
    /// LLM-запросы, tool calls, MCP, пробы, компакция). Дефолт false — минимальный лог.
    /// Включается из Настроек, set_setting, или правкой settings.json извне + перезапуск.
    /// См. <see cref="QwenPlayground.Core.Crash.DiagnosticsLog"/>.
    /// </summary>
    public bool DiagnosticsMode { get; set; } = false;

    /// <summary>
    /// Интервал автосохранения драфта окошка ввода (сек). Каждые N секунд, если текст
    /// изменился, он пишется в sessions/&lt;id&gt;/draft.txt — переживает обрыв питания/крах.
    /// 0 = автосохранение выключено (драфт всё равно восстанавливается при смене сессии/старте).
    /// См. <see cref="QwenPlayground.App.ViewModels.DraftKeeper"/>.
    /// </summary>
    public int DraftSaveIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// Периодичность TODO-напоминания в state-блоке (шагов агентного цикла, т.е. итераций).
    /// Список целей (sessions/&lt;id&gt;/TODO.json) показывается в &lt;state&gt; (a) сразу на шаге
    /// после изменения — агентом (TODO_add/TODO_manage) или владельцем (панель TODO в UI;
    /// источник подписывается «edited by user»); и (b) периодически каждые N шагов, даже без
    /// изменений. 0 = периодическое напоминание выключено (только при изменении).
    /// См. <see cref="QwenPlayground.Core.MetaInfo.TodoReminder"/>.
    /// </summary>
    public int TodoReminderInterval { get; set; } = 10;

    // ── MCP (Model Context Protocol) ────────────────────────────────────────────────

    /// <summary>
    /// MCP-серверы для подключения к сторонним инструментам (Blender, Unity, и т.д.).
    /// Каждый сервер expose'ит свои тулы, которые становятся доступны агенту.
    /// </summary>
    public List<McpServerConfig> McpServers { get; set; } = new();

    // ── QCP (Qwen Context Protocol) ────────────────────────────────────────────────

    /// <summary>
    /// QCP-модули — НАШИ внешние процессы (docs/QCP.md): length-prefixed кадры,
    /// capabilities, 0..N бинарных фреймов, events (wake), ambient state. В отличие от
    /// MCP (сторонние серверы) — специализированный внутренний протокол. Каждый модуль
    /// expose'ит свои тулы (namespaced {module}_{tool}) и может будить агента событиями.
    /// </summary>
    public List<QcpServerConfig> QcpModules { get; set; } = new();

    // ── Почта (IMAP/SMTP) ────────────────────────────────────────────────────────────

    /// <summary>
    /// Настройки почты — вложенная группа (план, раздел 14): config/mail.json слит в
    /// settings.json. MailSettings — POCO; шим MailSettings.Get()/Update() читает/пишет
    /// этот объект, mail-подсистема не меняется. Секреты внутри ([SettingSecret])
    /// маскируются в get_settings и регистрируются в SecretRedactor автоматически.
    /// </summary>
    public MailSettings Mail { get; set; } = new();
}
