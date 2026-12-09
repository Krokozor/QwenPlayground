using System.Globalization;
using System.Text;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.Core.MetaInfo;

/// <summary>
/// State-блок: open-close блок служебной информации, который приложение вставляет
/// в начало think-блока КАЖДОГО assistant-сообщения (и префиллит в генерацию).
/// Это снапшот статуса на момент генерации: msg_id, время, контекст cur/max, сборка,
/// nag и доска сообщений (note=) — всё, что является «системной информацией на данный
/// момент». Доска — произвольные однострочные анонсы из разных частей приложения
/// (см. <see cref="IStateAnnouncer"/> и <see cref="AnnouncementBoard"/>).
///
/// Блок ПЕРСИСТИРУЕТСЯ с сообщением: AgentLoop пришивает префилленный блок в
/// message.StateBlock (ответ модели его не содержит), шаблон рендерит его в начале
/// think каждого прошлого хода. Модель видит по каждому сообщению статус и как он
/// МЕНЯЕТСЯ (рост контекста, смена билда).
///
/// Формат — одна строка на поле, name=value, поле с пустым значением пропускается:
///   <state>
///   msg_id=2
///   time=2026-08-17 13:15:26
///   context=12345/32768
///   build=20260817-102607:success
///   note=memory: займись дедупом
///   </state>
/// Класс — единственный владелец блока: сборка (объект + WithNag), собственный рендер
/// (ToString), разбор (Parse), извлечение из текста (SplitLeading). Старые сообщения
/// без блока — не рендерится.
/// </summary>
public sealed class StateBlock
{
    /// <summary>Канонические маркеры по умолчанию (совместимость со старыми сообщениями/логами).</summary>
    public const string DefaultOpen = "<state>";
    public const string DefaultClose = "</state>";

    // Тестовый/контекстный override (AsyncLocal, чтобы не течь между параллельными тестами).
    private static readonly System.Threading.AsyncLocal<(string Open, string Close)?> MarkerOverride = new();

    /// <summary>Фиксирует маркеры для текущего async-контекста (тесты). Возвращает IDisposable для сброса.</summary>
    internal static IDisposable PushMarkers(string open, string close)
    {
        var previous = MarkerOverride.Value;
        MarkerOverride.Value = (open, close);
        return new MarkerScope(previous);
    }

    private sealed class MarkerScope((string Open, string Close)? previous) : IDisposable
    {
        public void Dispose() => MarkerOverride.Value = previous;
    }

    /// <summary>Текущий маркер начала (из настроек; пустое значение → дефолт).</summary>
    public static string Open => MarkerOverride.Value?.Open ?? NormalizeMarker(AppSettings.Get().StateBlockStart, DefaultOpen);

    /// <summary>Текущий маркер конца (из настроек; пустое значение → дефолт).</summary>
    public static string Close => MarkerOverride.Value?.Close ?? NormalizeMarker(AppSettings.Get().StateBlockEnd, DefaultClose);

    private static string NormalizeMarker(string? value, string fallback) =>
        string.IsNullOrEmpty(value) ? fallback : value;

    private static (string Open, string Close)[] MarkerPairs()
    {
        var open = Open;
        var close = Close;
        if (string.Equals(open, DefaultOpen, StringComparison.Ordinal) &&
            string.Equals(close, DefaultClose, StringComparison.Ordinal))
        {
            return new[] { (DefaultOpen, DefaultClose) };
        }
        // Настроенная пара — первой (актуальный формат), каноническая — fallback для старых сообщений.
        if (string.Equals(close, DefaultClose, StringComparison.Ordinal))
        {
            return new[] { (open, close) };
        }
        return new[] { (open, close), (DefaultOpen, DefaultClose) };
    }

    /// <summary>
    /// Срезает ведущие маркеры конца state-блока из reasoning: модель иногда «дозакрывает» state-блок
    /// (уже закрытый приложением) рефлексивно, и это улетает в контекст, подкармливая
    /// галлюцинацию (~1 из 7 чатов; чаты с дублированным закрывающим маркером теряют стабильность). Срез
    /// только у начала (не глобальный replace), чтобы не задеть легитимное упоминание
    /// маркера в тексте мыслей. Применяется на парсинге (QwenOutputParser) и рендере
    /// (QwenChatTemplate) — для новых и старых чатов. Учитывает настроенный маркер и канонический дефолт.
    /// </summary>
    public static string StripLeadingClose(string? reasoning)
    {
        if (string.IsNullOrEmpty(reasoning))
        {
            return string.Empty;
        }
        var result = reasoning;
        while (true)
        {
            var trimmed = result.TrimStart();
            var matched = false;
            foreach (var pair in MarkerPairs())
            {
                var close = pair.Close;
                if (trimmed.StartsWith(close, StringComparison.Ordinal))
                {
                    result = trimmed[close.Length..];
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                break;
            }
        }
        return result;
    }

    /// <summary>Стабильный ID сообщения (тот же, что получит сообщение при добавлении в разговор).</summary>
    public int? MsgId { get; set; }

    /// <summary>Момент сборки блока.</summary>
    public DateTime? Time { get; set; }

    /// <summary>Использованные токены контекста на момент генерации.</summary>
    public int? ContextUsed { get; set; }

    /// <summary>Максимальный размер контекста (лимит окна).</summary>
    public int? ContextMax { get; set; }

    /// <summary>ID сборки (например, 20260817-102607).</summary>
    public string? BuildId { get; set; }

    /// <summary>Статус сборки (success / pending / ...).</summary>
    public string? BuildStatus { get; set; }

    /// <summary>
    /// C#-трек сессии (фаза 2): на каком проекте работают csharp_*-тулы. Выводится
    /// не каждый рендер, а когда сработал CSharpStateLine (полка активна, 10 рендеров
    /// или изменение) — см. <see cref="CSharpStateLine"/>.
    /// </summary>
    public string? CSharp { get; set; }

    /// <summary>Всплывшие воспоминания (ассоциативный реколл).</summary>
    public List<MemoryRef> Memories { get; set; } = new();

    /// <summary>Пары воспоминаний, которые надмозг счёл похожими: модель мерджит или разводит.</summary>
    public List<MemoryPair> SimilarPairs { get; set; } = new();

    /// <summary>
    /// Периодическое напоминание про менеджмент памяти; эмитится как `mem_nag=`, НО текущий
    /// <see cref="StateBlockBuilder"/> это поле не заполняет: память-наг доставляет
    /// `MemorySurfacer` через `note=memory:...`. `mem_nag=` оставлено для совместимости/ручного вывода.
    /// </summary>
    public string? MemoryNag { get; set; }

    /// <summary>Напоминание про sanity_check при долгой работе без самопроверки (nag).</summary>
    public string? Nag { get; set; }

    /// <summary>
    /// Причина пробуждения heartbeat (heartbeat=): «ты проснулся: …». В режиме
    /// <c>HeartbeatMode=state_field</c> приложение будит чат собственным assistant-ходом
    /// (без user-сообщения) и кладёт причину сюда — модель видит её как служебный сигнал
    /// «тебя разбудили, вот зачем», а не как слова пользователя.
    /// </summary>
    public string? Heartbeat { get; set; }

    /// <summary>
    /// Свободная «доска сообщений»: произвольные куски, которые разные части приложения
    /// пушат в блок (наг дедупа, статусы, заметки). Рендерится строкой note=… после nag;
    /// парсер собирает их обратно в список (повторяющееся поле).
    /// </summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>Добавляет заметку на доску (пустые игнорируются).</summary>
    public void AddNote(string? note)
    {
        if (!string.IsNullOrWhiteSpace(note))
        {
            Notes.Add(note);
        }
    }

    /// <summary>
    /// Напоминание TODO-списка: строки пунктов («1. [ ] текст»), поле todo= повторяется.
    /// Попадает в блок не на каждом шаге, а когда сработал напоминатель (изменение
    /// агентом/владельцем или периодический интервал) — см. <see cref="TodoReminder"/>.
    /// </summary>
    public List<string> TodoLines { get; set; } = new();

    /// <summary>
    /// Источник изменения TODO (поле todo_src=): «edited by user (not by the agent)» —
    /// владелец правил список вручную (агент не должен гадать, почему цели поменялись),
    /// «periodic reminder» — периодическое напоминание без изменений. null — не рендерится
    /// (изменил сам агент — он и так знает).
    /// </summary>
    public string? TodoSource { get; set; }

    public sealed record MemoryPair(string A, string B);

    public sealed class MemoryRef
    {
        public string? Id { get; set; }
        public double? Relevance { get; set; }
        public string? Content { get; set; }

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{Id} | relevance ~{Relevance:0.00} | {Content}");
    }

    /// <summary>
    /// Собственный рендер блока: одна строка на поле (name=value), порядок фиксированный.
    /// Строковое представление = «каноничный» формат, который видит модель.
    /// </summary>
    public override string ToString()
    {
        var builder = new StringBuilder(128);
        builder.Append(Open).Append('\n');

        var first = true;
        void AppendField(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }
            // Текстовые поля однострочные по формату (парс режет блок на строки):
            // перенос внутри значения превращает хвост в мусорные поля.
            var safe = value.Replace("\r\n", " ").Replace('\n', ' ');
            if (!first)
            {
                builder.Append('\n');
            }
            builder.Append(name).Append('=').Append(safe);
            first = false;
        }

        AppendField("msg_id", MsgId?.ToString());
        AppendField("time", Time?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        // Пишем только парные значения: «context=/32768» собственный парс прочитать не может.
        AppendField("context",
            ContextUsed is null || ContextMax is null ? null : $"{ContextUsed}/{ContextMax}");
        AppendField("build", BuildId is null && BuildStatus is null ? null : $"{BuildId}:{BuildStatus}");
        AppendField("csharp", CSharp);
        foreach (var memory in Memories)
        {
            // Без Id/Relevance строка не разбирается ParseMemory — не рендерим её вовсе,
            // чтобы битая mem-строка не попала в блок.
            if (memory.Id is null || memory.Relevance is null)
            {
                continue;
            }
            AppendField("mem", memory.ToString());
        }
        foreach (var pair in SimilarPairs)
        {
            AppendField("pair", $"{pair.A} ~ {pair.B}");
        }
        AppendField("mem_nag", MemoryNag);
        AppendField("nag", Nag);
        AppendField("heartbeat", Heartbeat);
        // Доска сообщений: свободные заметки после служебных полей (одна строка на заметку).
        foreach (var note in Notes)
        {
            AppendField("note", note);
        }
        // TODO-напоминание: строки списка (todo= повторяется) + источник изменения.
        foreach (var line in TodoLines)
        {
            AppendField("todo", line);
        }
        AppendField("todo_src", TodoSource);

        if (!first)
        {
            builder.Append('\n');
        }
        builder.Append(Close);
        return builder.ToString();
    }

    /// <summary>
    /// Разбирает блок в объект. Принимает как полный блок с тегами, так и строку
    /// из SplitLeading (без тегов — нет, парсер ожидает именно блок). Не распарсилось
    /// ни одного поля — возвращает null.
    /// </summary>
    public static StateBlock? Parse(string? block)
    {
        if (string.IsNullOrEmpty(block))
        {
            return null;
        }
        var (parsed, _) = SplitLeading(block);
        return parsed;
    }

    /// <summary>
    /// Добавляет nag-напоминание в блок. Блок мутируется и возвращается; если блока нет —
    /// создаёт новый только с этим полем.
    /// </summary>
    public static StateBlock WithNag(StateBlock? block, string nag)
    {
        if (block is null)
        {
            block = new StateBlock();
        }
        block.Nag = nag;
        return block;
    }

    /// <summary>
    /// Добавляет причину пробуждения heartbeat (heartbeat=) в блок. Аналог <see cref="WithNag"/>:
    /// блок мутируется и возвращается; если блока нет — создаёт новый только с этим полем.
    /// </summary>
    public static StateBlock WithHeartbeat(StateBlock? block, string reason)
    {
        block ??= new StateBlock();
        block.Heartbeat = reason;
        return block;
    }

    /// <summary>
    /// Выделяет state-блок из начала текста (если он там есть). Возвращает
    /// (объект блока, остаток). Если блока нет — (null, исходный текст). Используется
    /// парсером на случай, если модель всё же повторила блок в ответе, и UI — чтобы
    /// показать блок своим цветом, отдельно от мыслей модели.
    /// </summary>
    public static (StateBlock? block, string tail) SplitLeading(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (null, text ?? string.Empty);
        }
        var trimmed = text.TrimStart();
        foreach (var pair in MarkerPairs())
        {
            if (!trimmed.StartsWith(pair.Open, StringComparison.Ordinal))
            {
                continue;
            }
            var end = trimmed.IndexOf(pair.Close, pair.Open.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                continue;
            }
            var block = trimmed[..(end + pair.Close.Length)];
            var rest = trimmed[(end + pair.Close.Length)..].TrimStart();
            // Галлюцинация модели: после префилла блока она иногда дублирует закрывающий
            // маркер (Close) — второй раз. Дубль остаётся в rest → попадает в Reasoning →
            // перерисовывается в истории на каждом рендере → модель видит его и повторяет
            // (самоподкрепляющийся цикл). Выковыриваем ВЕДУЩИЙ дубль: он почти никогда не
            // бывает реальным контентом (модель редко начинает ответ с закрывающего маркера),
            // так что ложное срабатывание исключено. Дальнейшие вхождения не трогаем.
            foreach (var closePair in MarkerPairs())
            {
                if (rest.StartsWith(closePair.Close, StringComparison.Ordinal))
                {
                    rest = rest[closePair.Close.Length..].TrimStart();
                    break;
                }
            }
            return (FromBlock(block, pair.Open, pair.Close), rest);
        }
        return (null, text);
    }

    /// <summary>Разбирает блок (с тегами) в объект. Не распарсилось — null.</summary>
    private static StateBlock? FromBlock(string block, string open, string close)
    {
        var state = new StateBlock();
        var any = false;
        var inner = block.Length >= open.Length + close.Length
            ? block[open.Length..^close.Length]
            : string.Empty;
        foreach (var line in inner.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }
            var name = trimmed[..equals].Trim();
            var value = trimmed[(equals + 1)..].Trim();
            switch (name)
            {
                case "msg_id":
                    if (int.TryParse(value, out var msgId))
                    {
                        state.MsgId = msgId;
                        any = true;
                    }
                    break;
                case "time":
                    if (DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    {
                        state.Time = time;
                        any = true;
                    }
                    break;
                case "context":
                    var parts = value.Split('/');
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0], out var used) &&
                        int.TryParse(parts[1], out var max))
                    {
                        state.ContextUsed = used;
                        state.ContextMax = max;
                        any = true;
                    }
                    break;
                case "build":
                    var colon = value.IndexOf(':');
                    if (colon >= 0)
                    {
                        state.BuildId = value[..colon];
                        state.BuildStatus = value[(colon + 1)..];
                    }
                    else
                    {
                        state.BuildId = value;
                    }
                    any = true;
                    break;
                case "csharp":
                    state.CSharp = value;
                    any = true;
                    break;
                case "mem":
                    var mem = ParseMemory(value);
                    if (mem is not null)
                    {
                        state.Memories.Add(mem);
                        any = true;
                    }
                    break;
                case "pair":
                    var ids = value.Split("~");
                    if (ids.Length == 2 && ids[0].Trim().Length > 0 && ids[1].Trim().Length > 0)
                    {
                        state.SimilarPairs.Add(new MemoryPair(ids[0].Trim(), ids[1].Trim()));
                        any = true;
                    }
                    break;
                case "mem_nag":
                    state.MemoryNag = value;
                    any = true;
                    break;
                case "nag":
                    state.Nag = value;
                    any = true;
                    break;
                case "heartbeat":
                    state.Heartbeat = value;
                    any = true;
                    break;
                case "note":
                    state.Notes.Add(value);
                    any = true;
                    break;
                case "todo":
                    state.TodoLines.Add(value);
                    any = true;
                    break;
                case "todo_src":
                    state.TodoSource = value;
                    any = true;
                    break;
            }
        }
        return any ? state : null;
    }

    private static MemoryRef? ParseMemory(string value)
    {
        // Формат: {Id} | relevance ~{Score:0.00} | {Content}
        var pipe = value.IndexOf(" | relevance ~", StringComparison.Ordinal);
        if (pipe < 0)
        {
            return null;
        }
        var relevanceStart = pipe + " | relevance ~".Length;
        var relevanceEnd = value.IndexOf(" | ", relevanceStart, StringComparison.Ordinal);
        if (relevanceEnd < 0 || !double.TryParse(value[relevanceStart..relevanceEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out var relevance))
        {
            return null;
        }
        return new MemoryRef
        {
            Id = value[..pipe],
            Relevance = relevance,
            Content = value[(relevanceEnd + 3)..]
        };
    }
}
