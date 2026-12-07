using BogDb.Core.Binder;

namespace BogDb.Core.Processor;

/// <summary>Maps bound projection slots to the positional columns discovered at execution.</summary>
internal sealed class YieldProjection
{
    internal readonly record struct Column(int Slot, string Name, bool FromWildcard);
    internal List<Column> Columns { get; } = new();
    internal bool IsResolved { get; } = true;
    private readonly IReadOnlyList<string> _slots;

    internal YieldProjection(IReadOnlyList<string> slots, ExecutionContext context)
    {
        _slots = slots;
        var names = slots.Where(name => !DynamicYieldExpression.IsSlot(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!DynamicYieldExpression.IsSlot(slot))
                Columns.Add(new(i, slot, false));
            else if (context.YieldColumns.TryGetValue(slot, out var fields))
                foreach (var field in fields)
                {
                    if (!names.Add(field))
                        throw new InvalidOperationException($"Variable {field} already exists in scope.");
                    Columns.Add(new(i, field, true));
                }
            else
                IsResolved = false;
        }
    }

    internal object[] Expand(object[] row)
    {
        var values = new object[Columns.Count];
        for (int i = 0; i < Columns.Count; i++)
        {
            var column = Columns[i];
            values[i] = column.FromWildcard
                ? ((IReadOnlyDictionary<string, object?>)row[column.Slot]).GetValueOrDefault(column.Name)!
                : row[column.Slot];
        }
        return values;
    }

    // A CALL subquery or DISTINCT above UNION still expects the first branch's bound slots.
    internal object[] Pack(object[] values)
    {
        var row = new object[_slots.Count];
        for (int i = 0; i < _slots.Count; i++)
            if (DynamicYieldExpression.IsSlot(_slots[i]))
                row[i] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Columns.Count; i++)
        {
            var column = Columns[i];
            if (column.FromWildcard)
                ((Dictionary<string, object?>)row[column.Slot])[column.Name] = values[i];
            else row[column.Slot] = values[i];
        }
        return row;
    }

    internal static void ObserveRow(IReadOnlyList<string> slots, object[] row, ExecutionContext context)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (!DynamicYieldExpression.IsSlot(slots[i]) || row[i] is not IReadOnlyDictionary<string, object?> map)
                continue;
            if (!context.YieldColumns.TryGetValue(slots[i], out var fields))
                context.YieldColumns[slots[i]] = fields = new(StringComparer.OrdinalIgnoreCase);
            fields.UnionWith(map.Keys);
        }
    }
}
