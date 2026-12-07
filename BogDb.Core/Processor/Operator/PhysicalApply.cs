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
    private readonly LogicalApply _apply;
    private readonly Main.BogDatabase? _database;

    private ExecutionState? _outerState;
    private ExecutionState? _inputBindings;
    private PhysicalOperator? _inner;
    private ExecutionState? _innerState;
    private bool _matched;

    public PhysicalApply(PhysicalOperator outer, LogicalApply apply, Main.BogDatabase? database, uint id)
        : base(PhysicalOperatorType.APPLY, outer, id)
    {
        _outer = outer;
        _apply = apply;
        _database = database;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        while (true)
        {
            if (_inner == null)
            {
                if (_outerState != null)
                    context.RestoreState(_outerState);
                if (!_outer.GetNextTuple(context))
                    return false;

                _outerState = context.CaptureState();
                // WITH can drop a name that the pattern introduces again. Projections retain
                // intermediate slots for ORDER BY, so remove any stale value under that name.
                var shadowed = false;
                foreach (var name in _apply.NewVariables)
                {
                    shadowed |= context.CurrentVariableIds?.Remove(name) == true;
                    shadowed |= context.CurrentVariableProperties?.Remove(name) == true;
                    shadowed |= context.CurrentScalarBindings?.Remove(name) == true;
                }
                _inputBindings = shadowed ? context.CaptureState() : _outerState;
                _inner = new PlanMapper(_database).MapApplyInner(_apply.Inner, _inputBindings);
                _matched = false;
            }
            else if (_innerState != null)
            {
                // Downstream operators may have overwritten bindings since our last yield.
                context.RestoreState(_innerState);
            }

            while (_inner.GetNextTuple(context))
            {
                if (!AgreesOnSharedVariables(context, _outerState!))
                    continue;

                _matched = true;
                _innerState = context.CaptureState();
                context.RestoreState(ExecutionState.Merge(_inputBindings!, _innerState));
                context.CurrentProjectionRow = null;
                return true;
            }

            _inner = null;
            _innerState = null;
            if (_apply.Optional && !_matched)
            {
                context.RestoreState(_outerState!);
                foreach (var name in _apply.NewVariables)
                {
                    // An explicit null also distinguishes this variable from a new CREATE target.
                    (context.CurrentVariableIds ??= new())[name] = null!;
                    context.CurrentVariableProperties?.Remove(name);
                    (context.CurrentScalarBindings ??= new())[name] = null;
                }
                context.CurrentProjectionRow = null;
                return true;
            }
        }
    }

    private bool AgreesOnSharedVariables(ExecutionContext context, ExecutionState outer)
    {
        foreach (var name in _apply.SharedVariables)
        {
            if (outer.CurrentVariableIds?.TryGetValue(name, out var id) != true)
                continue;
            if (id == null || context.CurrentVariableIds?.TryGetValue(name, out var innerId) != true || !Equals(id, innerId))
                return false;
            if (outer.CurrentVariableProperties?.GetValueOrDefault(name) is Main.NodeProperties node &&
                !string.Equals(node.TableName, Main.NodeProperties.Owner(context, name), System.StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
