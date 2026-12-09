using System;
using BogDb.Core.Common;
using BogDb.Core.Binder;
using BogDb.Core.ExpressionEvaluator;

namespace BogDb.Core.Processor.Operator.Limit;

/// <summary>
/// A Physical Operator filtering the resulting graph chunks stream by skipping a target node count.
/// </summary>
public sealed class Skip : PhysicalOperator
{
    private readonly PhysicalOperator _child;
    private readonly Expression _skipExpression;
    
    private bool _isEvaluated;
    private ulong _skipNumber;
    private ulong _currentSkipped;

    public Skip(
        PhysicalOperator child, 
        Expression skipExpression,
        uint id) 
        : base(PhysicalOperatorType.SKIP, id) // PhysicalOperatorType.SKIP handles routing 
    {
        _child = child;
        _skipExpression = skipExpression;
        
        _isEvaluated = false;
        _currentSkipped = 0;
    }

    private void EvaluateSkip(ExecutionContext context)
    {
        if (!_isEvaluated)
        {
            var result = ExpressionExecutionHelper.Evaluate(_skipExpression, context);
            long count = result is IConvertible c ? c.ToInt64(null) : 0;
            
            _skipNumber = count > 0 ? (ulong)count : 0;
            _isEvaluated = true;
        }
    }

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        EvaluateSkip(context);
        ulong count = rowLimit + Math.Min(_skipNumber, ulong.MaxValue - rowLimit);
        return _child.TryPrepareYieldSchema(context, count);
    }

    internal override Projection.PhysicalProjection.PreparedRow? ReadForDiscovery(ExecutionContext context, IReadOnlyCollection<string> required, bool allowConditional = false)
    {
        if (!SkipInput(context)) return null;
        return _child.ReadForDiscovery(context, required, allowConditional);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        return SkipInput(context) && _child.GetNextTuple(context);
    }

    private bool SkipInput(ExecutionContext context)
    {
        EvaluateSkip(context);
        while (_currentSkipped < _skipNumber)
        {
            if (!_child.GetNextTuple(context))
            {
                return false;
            }
            _currentSkipped++;
        }

        return true;
    }
}
