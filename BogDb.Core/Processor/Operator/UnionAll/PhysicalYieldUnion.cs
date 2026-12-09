using BogDb.Core.Binder;

namespace BogDb.Core.Processor.Operator.UnionAll;

/// <summary>A UNION with a runtime-width branch must align the expanded columns by position.</summary>
internal sealed class PhysicalYieldUnion : PhysicalOperator
{
    private readonly IReadOnlyList<BoundProjectionItem> _leftItems;
    private readonly string[] _leftColumns;
    private readonly string[] _rightColumns;
    private IEnumerator<bool>? _rows;

    internal override int UnionArmCount => Children[0].UnionArmCount + Children[1].UnionArmCount;

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        Children[0].TryPrepareYieldSchema(context, rowLimit);
        int leftCount = Children[0].UnionArmCount;
        if (leftCount >= context.SchemaArmLimit || new YieldProjection(_leftColumns, context).IsResolved) return true;

        int limit = context.SchemaArmLimit;
        try
        {
            context.SchemaArmLimit -= leftCount;
            if (_rightColumns.Any(DynamicYieldExpression.IsSlot))
                Children[1].TryPrepareYieldSchema(context, rowLimit);
            var right = new YieldProjection(_rightColumns, context);
            if (right.IsResolved) InferEmptyLeftSchema(right, context);
        }
        finally { context.SchemaArmLimit = limit; }
        return true;
    }

    internal PhysicalYieldUnion(PhysicalOperator left, PhysicalOperator right, IReadOnlyList<BoundProjectionItem> leftItems,
        IReadOnlyList<BoundProjectionItem> rightItems, uint id) : base(PhysicalOperatorType.UNION_ALL_SCAN, id)
    {
        Children.Add(left);
        Children.Add(right);
        _leftItems = leftItems;
        _leftColumns = leftItems.Select(item => item.ColumnName).ToArray();
        _rightColumns = rightItems.Select(item => item.ColumnName).ToArray();
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        _rows ??= ReadUnion(context).GetEnumerator();
        return _rows.MoveNext();
    }

    private IEnumerable<bool> ReadUnion(ExecutionContext context)
    {
        for (var branch = 0; branch < Children.Count; branch++)
        {
            var slots = branch == 0 ? _leftColumns : _rightColumns;
            using var rows = ReadBranch(Children[branch], slots, context).GetEnumerator();
            bool hasRow = rows.MoveNext();
            var source = new YieldProjection(slots, context);

            // A filtered branch may already know its schema. Even without a row it
            // can supply names to an earlier branch or reveal an arity mismatch.
            if (branch == 1 && source.IsResolved) InferEmptyLeftSchema(source, context);
            var target = branch == 0 ? source : new YieldProjection(_leftColumns, context);
            int minimumWidth = Math.Max(source.Columns.Count, context.UnionMinimumWidths.GetValueOrDefault(_leftItems));
            context.UnionMinimumWidths[_leftItems] = minimumWidth;
            if (target.IsResolved && (minimumWidth > target.Columns.Count ||
                ((hasRow || source.IsResolved) && source.Columns.Count != target.Columns.Count)))
                throw new InvalidOperationException("UNION branches must return the same number of columns.");
            while (hasRow)
            {
                var values = source.Expand(rows.Current);
                context.CurrentProjectionRow = target.Pack(values);
                yield return true;
                hasRow = rows.MoveNext();
            }
        }
    }

    private static IEnumerable<object[]> ReadBranch(PhysicalOperator branch, string[] slots, ExecutionContext context)
    {
        if (!slots.Any(DynamicYieldExpression.IsSlot))
        {
            while (branch.GetNextTuple(context))
                yield return context.CurrentProjectionRow ?? [];
            yield break;
        }

        var rows = BufferBranch(branch, slots, context);
        while (rows.TryDequeue(out var state))
        {
            context.RestoreState(state);
            yield return state.CurrentProjectionRow!;
        }
    }

    private static Queue<ExecutionState> BufferBranch(PhysicalOperator branch, string[] slots, ExecutionContext context)
    {
        var rows = new Queue<ExecutionState>();
        while (branch.GetNextTuple(context))
            rows.Enqueue(context.CaptureState());
        foreach (var row in rows)
            YieldProjection.ObserveRow(slots, row.CurrentProjectionRow!, context);
        return rows;
    }

    private void InferEmptyLeftSchema(YieldProjection source, ExecutionContext context)
    {
        // A wildcard behind LIMIT 0 may never run. Its width is the right branch's
        // width less any resolved columns on either side of the wildcard.
        var unresolved = _leftColumns.Where(slot => DynamicYieldExpression.IsSlot(slot) &&
            !context.YieldColumns.ContainsKey(slot)).ToArray();
        if (unresolved.Length == 0) return;
        if (unresolved.Length > 1 && new YieldProjection(_leftColumns, context).Columns.Count == source.Columns.Count)
        {
            foreach (var item in _leftItems)
                if (item.Expression is DynamicYieldExpression empty && unresolved.Contains(empty.VariableName))
                    context.RegisterYieldColumns(empty, []);
            return;
        }
        if (unresolved.Length > 1)
            throw new InvalidOperationException("Cannot infer the widths of multiple empty UNION wildcards.");
        var slot = unresolved[0];
        int index = Array.IndexOf(_leftColumns, slot);
        int before = new YieldProjection(_leftColumns[..index], context).Columns.Count;
        int after = new YieldProjection(_leftColumns[(index + 1)..], context).Columns.Count;
        var wildcard = (DynamicYieldExpression)_leftItems[index].Expression;
        context.InferredUnionSlots[slot] = Children[0].UnionArmCount;
        var names = source.Columns.Skip(before).Take(source.Columns.Count - before - after).Select(column => column.Name);
        if (context.PerRowExports.Contains(wildcard))
            context.YieldColumns[slot] = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        else
            context.RegisterYieldColumns(wildcard, names);
    }
}
