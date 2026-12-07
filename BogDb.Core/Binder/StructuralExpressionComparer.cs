using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace BogDb.Core.Binder;

/// <summary>
/// Compares bound expressions by structure, so two separately bound copies of <c>r.d</c> or
/// <c>x % 2</c> are equal. Kùzu matches expressions by their unique names to the same end.
/// Kinds it does not know compare by identity.
/// </summary>
internal sealed class StructuralExpressionComparer : IEqualityComparer<Expression>
{
    internal static readonly StructuralExpressionComparer Instance = new();

    public bool Equals(Expression? left, Expression? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.GetType() != right.GetType() ||
            left.ExpressionType != right.ExpressionType)
            return false;

        return (left, right) switch
        {
            (ProjectedColumnExpression a, ProjectedColumnExpression b) => a.Index == b.Index,
            (VariableExpression a, VariableExpression b) => a.VariableName == b.VariableName,
            (PropertyExpression a, PropertyExpression b) =>
                a.NodeVariableName == b.NodeVariableName && a.PropertyName == b.PropertyName,
            (LiteralExpression a, LiteralExpression b) => a.DataType == b.DataType && Equals(a.Value, b.Value),
            (BoundParameterExpression a, BoundParameterExpression b) => a.ParameterName == b.ParameterName,
            (BoundFunctionExpression a, BoundFunctionExpression b) =>
                string.Equals(a.FunctionName, b.FunctionName, StringComparison.OrdinalIgnoreCase) &&
                a.IsAggregate == b.IsAggregate && a.IsDistinct == b.IsDistinct &&
                a.Arguments.SequenceEqual(b.Arguments, this),
            (BoundComparisonExpression a, BoundComparisonExpression b) =>
                Equals(a.Left, b.Left) && Equals(a.Right, b.Right),
            (BoundBooleanExpression a, BoundBooleanExpression b) =>
                Equals(a.Left, b.Left) && (a.Right is null ? b.Right is null : Equals(a.Right, b.Right)),
            _ => false,
        };
    }

    public int GetHashCode(Expression expression) => expression switch
    {
        ProjectedColumnExpression column => HashCode.Combine(1, column.Index),
        VariableExpression variable => HashCode.Combine(2, variable.VariableName),
        PropertyExpression property => HashCode.Combine(3, property.NodeVariableName, property.PropertyName),
        LiteralExpression literal => HashCode.Combine(4, literal.DataType, literal.Value),
        BoundParameterExpression parameter => HashCode.Combine(5, parameter.ParameterName),
        BoundFunctionExpression function => function.Arguments.Aggregate(
            HashCode.Combine(6, StringComparer.OrdinalIgnoreCase.GetHashCode(function.FunctionName)),
            (hash, argument) => HashCode.Combine(hash, GetHashCode(argument))),
        BoundComparisonExpression comparison =>
            HashCode.Combine(7, comparison.ExpressionType, GetHashCode(comparison.Left), GetHashCode(comparison.Right)),
        BoundBooleanExpression boolean => HashCode.Combine(8, boolean.ExpressionType, GetHashCode(boolean.Left),
            boolean.Right is null ? 0 : GetHashCode(boolean.Right)),
        _ => RuntimeHelpers.GetHashCode(expression),
    };
}
