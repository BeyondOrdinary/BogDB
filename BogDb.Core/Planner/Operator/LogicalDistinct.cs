using BogDb.Core.Binder;

namespace BogDb.Core.Planner.Operator;

public sealed class LogicalDistinct : LogicalOperator
{
    internal IReadOnlyList<BoundProjectionItem>? ProjectionItems { get; init; }

    public LogicalDistinct(LogicalOperator child)
        : base(LogicalOperatorType.LOGICAL_DISTINCT, child)
    {
    }

    public override string GetExpressionsForPrinting()
    {
        return string.Empty;
    }
}
