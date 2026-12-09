using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Detach;

/// <summary>
/// Анонсер state-блока для откреплённых процессов: недоставленные события выхода этой
/// сессии (метка "detach") — агент видит их в процессе работы (паттерн pigeon: busy →
/// заметка в state, idle → wake). Каталог сессии динамический (селектор main-окна
/// переключает) — как PigeonStateAnnouncer. Менеджера нет — тишина.
/// </summary>
public sealed class DetachStateAnnouncer : IStateAnnouncer
{
    private readonly Func<string> _sessionDir;

    public DetachStateAnnouncer(Func<string> sessionDir)
    {
        _sessionDir = sessionDir;
    }

    public IReadOnlyList<StateAnnounce> GetAnnounces() =>
        DetachManager.TryGet(_sessionDir(), out var m) ? m.GetAnnounces() : [];
}
