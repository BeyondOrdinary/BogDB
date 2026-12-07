using System.Collections.Generic;
using System.Linq;

namespace BogDb.Core.Planner.Operator;

/// <summary>
/// Correlated join: evaluates <see cref="Inner"/> once for each row of the child (outer) plan,
/// with that row's variables bound, and pairs the row with each inner result.
///
/// Used for a MATCH whose pattern refers to variables bound by earlier clauses, e.g.
/// <c>UNWIND $rows AS row MATCH (a:N {id: row.src})</c> or
/// <c>MATCH (a) MATCH (b {id: a.id + 1})</c>. A plain join runs the pattern once, independently
/// of the outer rows, so those references would read whatever row happened to be bound.
///
/// The inner plan is not a child: optimizer rules (join reordering, pushdown) must not move it
/// across the per-row boundary. When <see cref="Optional"/>, an outer row with no inner result
/// is kept with the inner variables unbound (OPTIONAL MATCH).
/// </summary>
public sealed class LogicalApply : LogicalOperator
{
    public LogicalOperator Inner { get; }
    public bool Optional { get; }

    internal string[] SharedVariables { get; }
    internal string[] NewVariables { get; }

    public LogicalApply(LogicalOperator outer, LogicalOperator inner, IReadOnlySet<string> outerVariables,
        IReadOnlySet<string> innerVariables, bool optional)
        : base(LogicalOperatorType.LOGICAL_APPLY, outer)
    {
        Inner = inner;
        Optional = optional;
        SharedVariables = innerVariables.Where(outerVariables.Contains).ToArray();
        NewVariables = innerVariables.Except(outerVariables).ToArray();
    }

    public override string GetExpressionsForPrinting()
        => $"{(Optional ? "OptionalApply" : "Apply")}(inner: {Inner.OperatorType})";
}
