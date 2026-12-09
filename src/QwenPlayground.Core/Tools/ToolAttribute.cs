using QwenPlayground.Core.Chat;

namespace QwenPlayground.Core.Tools;

[AttributeUsage(AttributeTargets.Class)]
public sealed class ToolAttribute : Attribute
{
    public string Name { get; }
    public string Description { get; }

    /// <summary>Группа (полка): Core — всегда в промпте; Browser/CSharp — активируются по требованию.</summary>
    public ToolGroup Group { get; }

    /// <summary>
    /// Порядок в промпте (2026-11-12): сортировка (Order, Name) в ToolRegistry. int.MaxValue —
    /// не задан (инструмент в хвосте, по алфавиту). Назначается точечно: кластеры
    /// конфузабельных инструментов ставятся рядом (локальный контраст при генерации имени);
    /// частотой/«важностью» не используется — позиционного смещения у модели нет.
    /// </summary>
    public int Order { get; set; } = int.MaxValue;

    public ToolAttribute(string name, string description, ToolGroup group = ToolGroup.Core)
    {
        Name = name;
        Description = description;
        Group = group;
    }
}
