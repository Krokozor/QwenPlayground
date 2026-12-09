namespace QwenPlayground.Core.Chat;

/// <summary>
/// Группа (полка) инструмента. Core — всегда в системном промпте (базовый набор). Non-core
/// (Browser, CSharp) — активируются по требованию («скилл»): тулзы группы докидываются в промпт
/// только пока полка открыта, чтобы не перегружать внимание и не раздувать KV-кеш.
///
/// Стратегия выключения (минимизация пересчёта KV-кеша):
/// · Активация — немедленная: модель попросила → тулзы группы в промпте со следующего хода
///   (rebuild оправдан — способность явно нужна).
/// · Деактивация — staged: группа помечается в shelves_pending.json, но НЕ снимается сразу.
///   Снятие происходит только когда системный промпт и так меняется (сравнение с кэшем:
///   компакция/смена сессии/изменение слоёв) — деактивация батчится с неизбежным rebuild'ом,
///   а не создаёт собственный.
/// · Пере-активация отменяет pending (группа понадобилась снова → решение на выключение
///   откатывается, rebuild не происходит).
/// · Авто-выключение после компакции: если в оставшемся контексте ни одного ToolCall из
///   инструментов группы — группа снимается (бесплатно: компакция и так пересобирает промпт).
/// </summary>
public enum ToolGroup
{
    /// <summary>Базовый набор: всегда в промпте.</summary>
    Core = 0,

    /// <summary>WebView2-браузер: navigate/click/type/screenshot/extract/JS и т.п.</summary>
    Browser = 1,

    /// <summary>Roslyn: символы, ссылки, callers, диагностика, outline, class map.</summary>
    CSharp = 2,

    /// <summary>Рабочий стол: мышь, клавиатура, скриншоты, окна (Win32 P/Invoke).</summary>
    Desktop = 3,

    /// <summary>MCP: подключение к сторонним инструментам (Blender, Unity, и т.д.).</summary>
    Mcp = 4,

    /// <summary>Интуиция: логит-пробы собственной модели (choice/rating/vibe) — «спросить себя».</summary>
    Intuition = 5,

    /// <summary>
    /// Pigeon — мессенджер для Qwen'ов (docs/MESSANGER.md): канал чата на pigeon-сервере.
    /// Редко используемая способность — на полке; авто-активируется при подключении.
    /// </summary>
    Pigeon = 6,

    /// <summary>
    /// Почта (IMAP/SMTP): входящие в state-блоке, тулы для чтения/отправки/архивации.
    /// Настройки — AppSettings.Mail (MailSettings, settings.json); OAuth2 для Google.
    /// </summary>
    Mail = 7,

    /// <summary>
    /// Интерактивная консоль (Windows ConPTY): pty_start/pty_send/pty_read — процесс на
    /// псевдоконсоли (настоящий терминал: ReadConsole, «нажмите любую клавишу», stdin,
    /// экран). Трекинг — общий с shell detach (лог в сессии, уведомление о выходе).
    /// </summary>
    Console = 8,

    /// <summary>
    /// QCP (Qwen Context Protocol, docs/QCP.md): НАШИ внешние модули (Sandbox3D и будущие) —
    /// в отличие от MCP (сторонние серверы). length-prefixed кадры, capabilities, 0..N
    /// бинарных фреймов (рендеры), events (wake), ambient state. Тулы namespaced
    /// {module}_{tool}; модуль может будить агента событиями.
    /// </summary>
    Qcp = 9,

    /// <summary>
    /// Погонщик субагентов (spawn_subagent — always-on вход; эта полка — управление):
    /// subagent_send / subagent_status / subagent_read / subagent_continue / subagent_todo.
    /// Субагенты — персистентные чаты на диске, «свободно плавающие» (без ownership):
    /// любой чат может вести любой субагент по sessionId. Авто-активируется при спавне
    /// (настройка SubagentShelfAutoActivate).
    /// </summary>
    Subagents = 10
}
