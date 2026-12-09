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
                    if (!names.Add(field) && !(context.InferredUnionSlots.ContainsKey(slot) &&
                        context.PerRowExports.Any(export => export.VariableName == slot)))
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

    // Missing and explicit null fields have the same value after wildcard expansion.
    internal static object? GroupKey(object? value)
    {
        if (value is PositionalYieldRow pending) pending.ResolveNames();
        return value is IReadOnlyDictionary<string, object?> fields
            ? fields.Where(pair => pair.Value != null).ToDictionary(pair => pair.Key.ToUpperInvariant(), pair => pair.Value)
            : value;
    }

    internal static void ObserveRow(IReadOnlyList<string> slots, object[] row, ExecutionContext context)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (!DynamicYieldExpression.IsSlot(slots[i]) || row[i] is not IReadOnlyDictionary<string, object?> map)
                continue;
            if (map is PositionalYieldRow pending) pending.ResolveNames();
            if (!context.YieldColumns.TryGetValue(slots[i], out var fields))
                context.YieldColumns[slots[i]] = fields = new(StringComparer.OrdinalIgnoreCase);
            fields.UnionWith(map.Keys);
        }
    }
}

/// <summary>A fallback UNION row retains its ordinal values while its exported schema is being inferred.</summary>
internal sealed class PositionalYieldRow(PositionalYieldSchema schema, object?[] values)
    : IReadOnlyDictionary<string, object?>
{
    internal PositionalYieldSchema Schema => schema;
    internal object?[] Cells => values;
    internal void ResolveNames() => schema.ResolveNames();
    public IEnumerable<string> Keys => schema.Columns.Take(values.Length);
    public IEnumerable<object?> Values => values;
    public int Count => values.Length;
    public bool ContainsKey(string key) => TryGetValue(key, out _);
    public object? this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
    public bool TryGetValue(string key, out object? value)
    {
        int i = 0;
        foreach (var name in Keys)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(name, key))
            {
                value = values[i];
                return true;
            }
            i++;
        }
        value = null;
        return false;
    }
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
        Keys.Zip(values, KeyValuePair.Create).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed record PositionalYieldSchema(Func<HashSet<string>> GetColumns, Action ResolveNames)
{
    internal HashSet<string> Columns => GetColumns();
}
