using System;
using BogDb.Core.Common;
using BogDb.Core.Binder;
using BogDb.Core.ExpressionEvaluator;

namespace BogDb.Core.Processor.Operator.Limit;

/// <summary>
/// A terminal Physical Operator filtering the resulting graph chunks stream up to a constant count.
/// Supports SKIP and LIMIT pipelines.
/// </summary>
public sealed class Limit : PhysicalOperator
{
    private readonly PhysicalOperator _child;
    private readonly Expression _limitExpression;
    
    private bool _isEvaluated;
    private ulong _limitNumber;
    private ulong _currentYielded;

    public Limit(
        PhysicalOperator child, 
        Expression limitExpression,
        uint id) 
        : base(PhysicalOperatorType.LIMIT, id)
    {
        _child = child;
        _limitExpression = limitExpression;
        
        _isEvaluated = false;
        _currentYielded = 0;
    }

    private ulong GetLimit(ExecutionContext context)
    {
        if (!_isEvaluated)
        {
            var result = ExpressionExecutionHelper.Evaluate(_limitExpression, context);
            long count = result is IConvertible c ? c.ToInt64(null) : 0;
            
            _limitNumber = count > 0 ? (ulong)count : 0;
            _isEvaluated = true;
        }

        return _limitNumber;
    }

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        ulong count = Math.Min(rowLimit, GetLimit(context));
        return count == 0 || _child.TryPrepareYieldSchema(context, count);
    }

    internal override Projection.PhysicalProjection.PreparedRow? ReadForDiscovery(ExecutionContext context, IReadOnlyCollection<string> required, bool allowConditional = false)
    {
        if (_currentYielded >= GetLimit(context)) return null;
        var row = _child.ReadForDiscovery(context, required);
        if (row != null) _currentYielded++;
        return row;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (_currentYielded >= GetLimit(context))
        {
            return false;
        }

        if (_child.GetNextTuple(context))
        {
            _currentYielded++;
            return true;
        }

        return false;
    }
}
