using BogDb.Core.Binder;

namespace BogDb.Core.Planner.Operator;

public sealed class LogicalUnionAll : LogicalOperator
{
    internal IReadOnlyList<BoundProjectionItem>? LeftColumns { get; init; }
    internal IReadOnlyList<BoundProjectionItem>? RightColumns { get; init; }
    public LogicalUnionAll(LogicalOperator left, LogicalOperator right)
        : base(LogicalOperatorType.LOGICAL_UNION_ALL, left, right)
    {
    }

    public override string GetExpressionsForPrinting()
    {
        return string.Empty;
    }
}
