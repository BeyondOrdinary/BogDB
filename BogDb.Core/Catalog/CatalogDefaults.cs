using System;
using System.Collections.Generic;
using System.Globalization;

namespace BogDb.Core.Catalog;

/// <summary>
/// Fills declared column defaults, such as <c>ALTER TABLE T ADD a INT64[2] DEFAULT [7, 8]</c>, into a new
/// row that omits those properties. Shared by Cypher CREATE, the create branch of MERGE and the C#
/// write API, so every insert path stores the same default.
/// </summary>
internal static class CatalogDefaults
{
    public static void Apply(TableCatalogEntry? entry, Dictionary<string, object> properties)
    {
        if (entry == null)
            return;

        foreach (var property in entry.GetProperties())
        {
            if (properties.ContainsKey(property.Name) || string.IsNullOrWhiteSpace(property.DefaultExpressionName))
                continue;
            if (!TryParseLiteral(property.DefaultExpressionName, out var value) || value is null)
                continue;
            var coerced = PropertyValueCoercion.CoercePropertyValue(property, value);
            if (coerced is not null)
                properties[property.Name] = coerced;
        }
    }

    /// <summary>
    /// Parses the source text of a literal default: null, a boolean, a quoted string, a number, or a
    /// list of those, such as <c>[0.5, 0.5]</c> or <c>['a', 'b']</c>.
    /// </summary>
    internal static bool TryParseLiteral(string raw, out object? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }
        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '\'' && trimmed[^1] == '\'') || (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            value = trimmed[1..^1]
                .Replace("\\'", "'")
                .Replace("\\\"", "\"")
                .Replace("\\\\", "\\")
                .Replace("\\n", "\n")
                .Replace("\\t", "\t")
                .Replace("\\r", "\r");
            return true;
        }
        if (trimmed.StartsWith('['))
        {
            try
            {
                value = Processor.Operator.Persistent.CopyNode.ParseListLiteral(trimmed);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
        {
            value = longValue;
            return true;
        }
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue))
        {
            value = doubleValue;
            return true;
        }

        return false;
    }
}
