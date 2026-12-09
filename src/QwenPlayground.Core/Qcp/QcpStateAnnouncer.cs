using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Ambient state QCP-модулей в state-блоке (docs/QCP.md §7). Pull-анонсер: при каждой
/// сборке state-блока отчитывается о ТЕКУЩЕМ состоянии каждого подключённого модуля
/// (его StateLine). Пусто — если модулей нет или они не присылали state.
///
/// Механика (как PigeonStateAnnouncer/DetachStateAnnouncer): pull, per-render, метка
/// «qcp:&lt;module&gt;». Строка видна агенту БЕЗ wake и БЕЗ tool call.
/// </summary>
public sealed class QcpStateAnnouncer : IStateAnnouncer
{
    public IReadOnlyList<StateAnnounce> GetAnnounces()
    {
        var manager = QcpService.Instance;
        if (manager is null)
            return [];

        var result = new List<StateAnnounce>();
        foreach (var (name, client) in manager.Clients)
        {
            var line = client.StateLine;
            if (string.IsNullOrWhiteSpace(line))
                continue; // модуль не присылал state — тишина
            result.Add(new StateAnnounce
            {
                Label = "qcp:" + name,
                Messages = [line]
            });
        }
        return result;
    }
}
