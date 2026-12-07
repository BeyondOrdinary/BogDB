using System.Collections.Generic;
using BogDb.Core.Planner.Operator;

namespace BogDb.Core.Processor.Operator;

/// <summary>
/// Physical form of <see cref="LogicalApply"/>. For each outer row it builds a fresh physical
/// plan for the inner pattern (operators keep per-run state and cannot be reset), runs it with
/// the outer row's bindings in the context, and emits the outer row merged with each result.
/// Node scans in the inner plan carry the outer bindings forward (see
/// <see cref="Scan.ScanNodeProperty.OuterBindings"/>), so inline properties and pushed-down
/// predicates that read outer variables see this row's values.
/// </summary>
internal sealed class PhysicalApply : PhysicalOperator
{
    private readonly PhysicalOperator _outer;
    private readonly LogicalOperator _inner;
    private readonly bool _optional;
    private readonly Main.BogDatabase? _database;

    private ExecutionState? _outerState;
    private List<ExecutionState>? _innerRows;
    private int _innerIndex;

    public PhysicalApply(PhysicalOperator outer, LogicalOperator inner, bool optional, Main.BogDatabase? database, uint id)
        : base(PhysicalOperatorType.APPLY, outer, id)
    {
        _outer = outer;
        _inner = inner;
        _optional = optional;
        _database = database;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        while (true)
        {
            if (_innerRows != null && _innerIndex < _innerRows.Count)
            {
                context.RestoreState(ExecutionState.Merge(_outerState!, _innerRows[_innerIndex++]));
                context.CurrentProjectionRow = null;
                return true;
            }

            // Hand the outer side back its own last row, not the merged row emitted above.
            // Operators such as UNWIND update only their own binding on the next pull, so the
            // previous inner bindings would otherwise leak into the next outer row.
            if (_outerState != null)
                context.RestoreState(_outerState);
            if (!_outer.GetNextTuple(context))
                return false;

            _outerState = context.CaptureState();
            _innerRows = RunInner(context, _outerState);
            _innerIndex = 0;

            if (_innerRows.Count == 0 && _optional)
            {
                // OPTIONAL MATCH: keep the outer row; the inner variables stay unbound (null).
                context.RestoreState(_outerState);
                context.CurrentProjectionRow = null;
                _innerRows = null;
                return true;
            }
        }
    }

    private List<ExecutionState> RunInner(ExecutionContext context, ExecutionState outerState)
    {
        var root = new PlanMapper(_database).MapApplyInner(_inner, outerState);
        var rows = new List<ExecutionState>();
        context.RestoreState(outerState);
        while (root.GetNextTuple(context))
        {
            var row = context.CaptureState();
            // A variable bound outside and re-matched inside (MATCH (a) ... MATCH (a)-[]->(b))
            // must refer to the same entity, as a join on that variable would require.
            if (AgreesOnSharedVariables(outerState, row))
                rows.Add(row);
        }
        context.RestoreState(outerState);
        return rows;
    }

    private static bool AgreesOnSharedVariables(ExecutionState outer, ExecutionState inner)
    {
        if (outer.CurrentVariableIds == null || inner.CurrentVariableIds == null)
            return true;

        foreach (var (name, id) in outer.CurrentVariableIds)
        {
            if (inner.CurrentVariableIds.TryGetValue(name, out var innerId) && !Equals(id, innerId))
                return false;
        }
        return true;
    }
}
