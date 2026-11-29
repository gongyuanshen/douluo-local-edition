using System.Diagnostics.Tracing;

namespace LocalEdition.Server;

[EventSource(Name = "Douluo-BattleInputAudit")]
internal sealed class BattleInputAudit : EventSource
{
    internal static readonly BattleInputAudit Log = new();

    [NonEvent]
    internal void EquipmentSelection(int rows, bool indexed)
    {
        if (IsEnabled()) Write("EquipmentSelection", new EventSourceOptions { Level = EventLevel.Verbose },
            new { Rows = rows, Indexed = indexed });
    }

    [NonEvent]
    internal void SoulToolHistory(int rows, bool prefixReused)
    {
        if (IsEnabled()) Write("SoulToolHistory", new EventSourceOptions { Level = EventLevel.Verbose },
            new { Rows = rows, PrefixReused = prefixReused });
    }
}
