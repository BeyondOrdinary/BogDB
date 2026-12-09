using BogDb.Core.Common;

namespace BogDb.Core.Binder;

/// <summary>
/// A bound expression representing a variable lookup.
/// </summary>
public class VariableExpression : Expression
{
    public string VariableName { get; }

    /// <summary>Set by Binder when this variable is a bound QueryNode.</summary>
    public QueryNode? QueryNode { get; set; }
    public QueryRel? QueryRel { get; set; }

    internal bool IsGraphEntity => QueryNode != null || QueryRel != null;

    internal VariableExpression ProjectAs(string name)
    {
        if (name == VariableName) return this;
        List<PropertyExpression> Properties(IReadOnlyList<PropertyExpression> properties) =>
            properties.Select(p => new PropertyExpression(p.PropertyName, name, p.DataType, p.TableName)
                { OwnerIsRelationship = p.OwnerIsRelationship }).ToList();
        return new VariableExpression(name, DataType)
        {
            QueryNode = QueryNode is { } n ? new QueryNode(name, n.UniqueName, n.TableNames.ToList(),
                Properties(n.PropertyExpressions), []) : null,
            QueryRel = QueryRel is { } r ? new QueryRel(name, r.TableNames.ToList(), r.AllowedConnections.ToList(),
                r.Direction, r.SrcNode, r.DstNode, Properties(r.PropertyExpressions), [], null,
                r.LowerBound, r.UpperBound, r.PathVariableName) : null,
            StructFields = StructFields,
            KnownListElement = KnownListElement
        };
    }

    public VariableExpression(string variableName, LogicalTypeID dataType)
        : base(ExpressionType.VARIABLE, dataType)
    {
        VariableName = variableName;
    }
}

/// <summary>A reference to a column of the row produced by a projection or aggregation.</summary>
internal sealed class ProjectedColumnExpression(string name, LogicalTypeID type, int index)
    : VariableExpression(name, type)
{
    public int Index { get; } = index;
}

/// <summary>The columns of a schemaless table function travel together until execution discovers their names.</summary>
internal sealed class DynamicYieldExpression(string id)
    : VariableExpression(Prefix + id, LogicalTypeID.ANY)
{
    private const string Prefix = "\0yield";
    internal static bool IsSlot(string name) => name.StartsWith(Prefix, StringComparison.Ordinal);
    internal HashSet<string> ConflictingNames { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class DynamicYieldField(string name, string[] slots) : VariableExpression(name, LogicalTypeID.ANY)
{
    internal string[] Slots { get; } = slots;
}
