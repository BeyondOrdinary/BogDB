using System;
using System.Collections.Generic;
using BogDb.Core.Binder;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator;

internal static class InlinePropertyMatcher
{
    internal static bool Matches(IReadOnlyList<(string Key, Expression Value)> predicates,
        Expression? bag, Dictionary<string, object> properties, ExecutionContext context, object? nodeId = null)
    {
        bool MatchesValue(string key, object? expected)
        {
            if (!properties.TryGetValue(key, out var actual))
            {
                if (nodeId == null || !key.Equals("id", StringComparison.OrdinalIgnoreCase))
                    return false;
                actual = nodeId;
            }
            return StructuralValueComparer.AreEqual(actual, TypeCoercionHelper.Normalize(expected));
        }

        foreach (var (key, expression) in predicates)
            if (!MatchesValue(key, ExpressionExecutionHelper.Evaluate(expression, context)))
                return false;

        if (bag == null)
            return true;
        if (ExpressionExecutionHelper.Evaluate(bag, context) is not IDictionary<string, object> values)
            return false;
        foreach (var (key, value) in values)
            if (!MatchesValue(key, value))
                return false;
        return true;
    }
}
