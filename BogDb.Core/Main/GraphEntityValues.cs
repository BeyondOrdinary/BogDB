using System;
using System.Collections.Generic;

namespace BogDb.Core.Main;

// Keep binding metadata out of the user-visible property map.
internal sealed class NodeProperties : Dictionary<string, object>
{
    internal string TableName { get; }
    internal object? NodeId { get; set; }

    internal NodeProperties(string tableName, int capacity)
        : base(capacity, StringComparer.OrdinalIgnoreCase) => TableName = tableName;

    internal NodeProperties(string tableName, IDictionary<string, object> properties)
        : base(properties, StringComparer.OrdinalIgnoreCase) => TableName = tableName;

    internal static string? Owner(Processor.ExecutionContext context, string variable)
        => context.CurrentVariableProperties?.GetValueOrDefault(variable) is NodeProperties node
            ? node.TableName : null;
}

internal sealed class RelationshipValue : Dictionary<string, object>
{
    internal RelRowRef Row { get; }

    internal RelationshipValue(RelRowRef row, IDictionary<string, object> properties)
        : base(properties, StringComparer.OrdinalIgnoreCase) => Row = row;
}
