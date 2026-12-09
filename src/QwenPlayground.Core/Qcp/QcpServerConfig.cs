namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Конфигурация одного QCP-модуля (внешнего процесса, stdio).
/// QCP — внутренний специализированный протокол харнесса (docs/QCP.md):
/// length-prefixed кадры, envelope, 0..N бинарных фреймов, events/wake, ambient state.
/// </summary>
public sealed class QcpServerConfig
{
    /// <summary>Уникальное имя модуля (метка в state-блоке: qcp:&lt;name&gt;, имя shelf-группы).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Включён ли модуль (подключается при старте).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Переподключать модуль, если его процесс умер (фоновый supervisor в
    /// <see cref="QcpServerManager"/>). По умолчанию <c>false</c>: при разработке модуля
    /// авто-рестарт мешает (агент останавливает процесс для ребилда — он не должен
    /// «восставать из мёртвых»). Ручное отключение (<see cref="QcpServerManager.DisconnectAsync"/>,
    /// в т.ч. через qcp_disconnect или кнопку UI) подавляет рестарт до следующего явного
    /// подключения (ConnectAsync/qcp_reload).
    /// </summary>
    public bool AutoRestart { get; set; }

    /// <summary>Исполняемый файл (stdio), например "python" или "C:\tools\module.exe".</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Аргументы командной строки.</summary>
    public List<string> Args { get; set; } = new();

    /// <summary>Переменные окружения процесса.</summary>
    public Dictionary<string, string> Env { get; set; } = new();

    /// <summary>Человекочитаемое описание (для таблицы shelf).</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// URL транспорта. Пусто — stdio (харнесс запускает процесс: Command+Args).
    /// <c>tcp://host:port</c> — харнесс подключается к модулю, который слушает на этом
    /// адресе (модуль на другой машине / запущен отдельно — remote-модуль, qcp/docs/QCP.md §2.1).
    /// При tcp-URL поле Command не используется.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// GUID чата, к которому привязан этот клиент. Пушится в поле <c>chat</c> каждого
    /// request (docs/QCP.md §9) — даёт модулю дифференцировать чаты (per-chat state/branches).
    /// Пусто — модуль не дифференцирует (один чат — одно состояние).
    /// </summary>
    public string ChatGuid { get; set; } = string.Empty;

    /// <summary>
    /// Токен для аутентификации модуля (R6a). Если задан — QcpClient отправляет его модулю
    /// auth-кадром (type="auth", payload.token) сразу после коннекта, до получения capabilities
    /// (qcp/docs/QCP.md §5.2 «Аутентификация»). Модуль, у которого сконфигурирован токен,
    /// отклонит коннект без совпадения (error-кадр). Пусто/null — токен не отправляется;
    /// модули без токена auth-кадры не ждут и не проверяют.
    /// </summary>
    public string? Token { get; set; }
}
