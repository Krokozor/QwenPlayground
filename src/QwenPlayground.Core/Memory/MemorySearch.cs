using System.Globalization;

namespace QwenPlayground.Core.Memory;

/// <summary>
/// Ручной поиск по памяти — ОТДЕЛЬНЫЙ от ассоциативного реколла (<see cref="MemoryRecall"/>).
/// Чёткое разделение, чтобы не путать режимы:
///   · РЕКОЛЛ (<see cref="MemoryRecall.RecallAsync"/>) — по КЛАССИФИКАЦИИ: только
///     классифицированные факты, запрос классифицируется, семантический overlap + rerank.
///     Это «один механизм» памяти: копим → классифицируем → реколлим.
///   · ПОИСК (этот класс) — детерминированный, БЕЗ LLM, по явным критериям. Не ранжирует
///     по релевантности и не «всплывает» факты — просто находит совпадения.
/// Режимы поиска (единый вход, каждый — отдельный метод):
///   · #1 <see cref="ByText"/> — подстрока/ключевик в тексте факта;
///   · #2 <see cref="ByParameters"/> — по порогам словаря классификатора (A,B,C &gt; X);
///   · #3 по классификации — это и есть <see cref="MemoryRecall.RecallAsync"/> (не дублируем).
/// Все режимы работают по уникальным id фактов (факт = один файл), дублей в результатах
/// нет по построению; семантические дубли (один факт дважды) — работа сканера
/// <see cref="MemorySimilarity"/>, отдельная история.
/// </summary>
public static class MemorySearch
{
    /// <summary>
    /// Режим #1: все факты, чей текст содержит подстроку (case-insensitive).
    /// Детерминированно, без LLM и без классификации — «найти все, где упоминается X».
    /// Пустой/белый запрос — пусто (не «всё»).
    /// </summary>
    public static IReadOnlyList<MemoryItem> ByText(MemoryStore store, string substring)
    {
        if (string.IsNullOrWhiteSpace(substring))
        {
            return [];
        }
        return store.List()
            .Where(i => i.Content.Contains(substring, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Режим #2: факты, чьи категории-слои превышают заданные пороги. Запрос — список пар
    /// «буква&gt;порог» через запятую (например <c>"A&gt;0.3, B&gt;0.2"</c>); факт совпадает,
    /// если КАЖДАЯ заданная категория имеет вероятность строго выше порога. Неслоёные факты
    /// не совпадают (нет категорий для сравнения). Детерминированно, без LLM — работает даже
    /// когда компаньон недоступен (слои уже посчитаны). Пустой/непарсеющийся запрос — пусто.
    /// </summary>
    public static IReadOnlyList<MemoryItem> ByParameters(MemoryStore store, string query)
        => ByParameters(store, ParseThresholds(query));

    /// <summary>
    /// Режим #2 (структурный ввод из UI): факты, чьи категории-слои превышают заданные пороги.
    /// Факт совпадает, если КАЖДАЯ заданная пара (буква, порог) имеет вероятность строго выше
    /// порога. Неслоёные факты не совпадают (нет категорий для сравнения). Пустой список пар —
    /// пусто. Детерминированно, без LLM.
    /// </summary>
    public static IReadOnlyList<MemoryItem> ByParameters(
        MemoryStore store, IReadOnlyList<(string Letter, double Threshold)> thresholds)
    {
        if (thresholds is null || thresholds.Count == 0)
        {
            return [];
        }
        return store.List()
            .Where(i => thresholds.All(t =>
                i.CategoryLayers.TryGetValue(t.Letter, out var p) && p > t.Threshold))
            .ToList();
    }

    /// <summary>
    /// Разбор запроса режимa #2: «A&gt;0.3, B&gt;0.2» → пары (буква, порог). Гибко к пробелам,
    /// регистру и разделителям; невалидные части (без '&gt;', не-буква, не-число) отбрасываются.
    /// </summary>
    private static List<(string Letter, double Threshold)> ParseThresholds(string query)
    {
        var result = new List<(string, double)>();
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }
        foreach (var part in query.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('>');
            if (idx <= 0)
            {
                continue;
            }
            var letter = part[..idx].Trim().ToUpperInvariant();
            if (letter.Length != 1 || !char.IsLetter(letter[0]))
            {
                continue;
            }
            if (double.TryParse(part[(idx + 1)..].Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var threshold))
            {
                result.Add((letter, threshold));
            }
        }
        return result;
    }
}
