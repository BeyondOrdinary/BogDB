using BogDb.Core.Binder;

namespace BogDb.Core.Processor.Operator.UnionAll;

/// <summary>A UNION with a runtime-width branch must align the expanded columns by position.</summary>
internal sealed class PhysicalYieldUnion : PhysicalOperator
{
    private readonly string[] _leftColumns;
    private readonly string[] _rightColumns;
    private IEnumerator<bool>? _rows;

    internal PhysicalYieldUnion(PhysicalOperator left, PhysicalOperator right, string[] leftColumns,
        string[] rightColumns, uint id) : base(PhysicalOperatorType.UNION_ALL_SCAN, id)
    {
        Children.Add(left);
        Children.Add(right);
        _leftColumns = leftColumns;
        _rightColumns = rightColumns;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        _rows ??= ReadUnion(context).GetEnumerator();
        return _rows.MoveNext();
    }

    private IEnumerable<bool> ReadUnion(ExecutionContext context)
    {
        YieldProjection? target = null;
        for (var branch = 0; branch < Children.Count; branch++)
        {
            var slots = branch == 0 ? _leftColumns : _rightColumns;
            YieldProjection? source = null;
            foreach (var row in ReadBranch(Children[branch], slots, context))
            {
                source ??= new YieldProjection(slots, context);
                if (target == null && branch == 1) InferEmptyLeftSchema(source, context);
                target ??= new YieldProjection(_leftColumns, context);
                context.CurrentProjectionRow = target.Pack(source.Expand(row));
                yield return true;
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

        // Observe the branch's actual output, respecting its filters and LIMIT. A later
        // outer row may contribute additional fields to a wildcard.
        var rows = new Queue<ExecutionState>();
        while (branch.GetNextTuple(context))
        {
            YieldProjection.ObserveRow(slots, context.CurrentProjectionRow!, context);
            rows.Enqueue(context.CaptureState());
        }
        while (rows.TryDequeue(out var state))
        {
            context.RestoreState(state);
            yield return state.CurrentProjectionRow!;
        }
    }

    private void InferEmptyLeftSchema(YieldProjection source, ExecutionContext context)
    {
        // A wildcard behind LIMIT 0 may never run. Its width is the right branch's
        // width less any resolved columns on either side of the wildcard.
        var unresolved = _leftColumns.Where(slot => DynamicYieldExpression.IsSlot(slot) &&
            !context.YieldColumns.ContainsKey(slot)).ToArray();
        if (unresolved.Length == 0) return;
        if (unresolved.Length > 1)
            throw new InvalidOperationException("Cannot infer the widths of multiple empty UNION wildcards.");
        var slot = unresolved[0];
        int index = Array.IndexOf(_leftColumns, slot);
        int before = new YieldProjection(_leftColumns[..index], context).Columns.Count;
        int after = new YieldProjection(_leftColumns[(index + 1)..], context).Columns.Count;
        context.YieldColumns[slot] = source.Columns.Skip(before).Take(source.Columns.Count - before - after)
            .Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
