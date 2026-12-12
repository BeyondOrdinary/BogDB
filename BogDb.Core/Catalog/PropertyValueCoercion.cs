using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BogDb.Core.Common;

namespace BogDb.Core.Catalog;

internal static class PropertyValueCoercion
{
    public static Dictionary<string, object> CoerceProperties(
        TableCatalogEntry? tableEntry,
        IDictionary<string, object> properties,
        Dictionary<string, object>? destination = null)
    {
        var coerced = destination ?? new Dictionary<string, object>(properties.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in properties)
        {
            if (tableEntry != null && tableEntry.ContainsProperty(key))
            {
                var property = tableEntry.GetProperty(key);
                var coercedValue = CoercePropertyValue(property, value);
                if (coercedValue is not null)
                    coerced[key] = coercedValue;
                continue;
            }

            coerced[key] = TypeCoercionHelper.Normalize(value) ?? string.Empty;
        }

        return coerced;
    }

    public static object? CoercePropertyValue(PropertyDefinition property, object? value)
    {
        if (value is null)
            return null;

        if (property.ColumnDef.Type == LogicalTypeID.SERIAL)
            return TypeCoercionHelper.Normalize(value) switch
            {
                long n => n,
                double n => checked((long)Math.Round(n, MidpointRounding.ToEven)),
                _ => throw new InvalidOperationException($"Property '{property.Name}' requires a numeric SERIAL value.")
            };
        var descriptor = property.TypeDescriptor;
        if (!descriptor.IsNestedList)
        {
            var scalar = TypeCoercionHelper.Normalize(value);
            // An integer written to a DOUBLE or FLOAT column is stored as a double, as in Kùzu.
            // Mixing long and double values in one column broke its ordering and statistics.
            return scalar is long integer && descriptor.LeafType is LogicalTypeID.DOUBLE or LogicalTypeID.FLOAT
                ? (double)integer
                : scalar;
        }

        return CoerceNestedList(property.Name, descriptor, value, level: 0);
    }

    /// <summary>
    /// Converts a list value to a list or fixed-size array type, such as <c>FLOAT[3]</c>. Throws when the
    /// value is not a list of that shape.
    /// </summary>
    public static object? CoerceToDeclaredType(string name, DeclaredTypeDescriptor descriptor, object? value)
        => descriptor.IsNestedList
            ? CoerceNestedList(name, descriptor, value, level: 0)
            : TypeCoercionHelper.Normalize(value);

    private static object? CoerceNestedList(
        string propertyName,
        DeclaredTypeDescriptor descriptor,
        object? value,
        int level)
    {
        if (value is null)
            return null;

        if (level == descriptor.ListDepth)
            return value is string text && descriptor.LeafType != LogicalTypeID.STRING
                ? ParseLeafText(propertyName, descriptor, text)
                : CoerceLeafValue(descriptor.LeafType, value);

        if (value is string || value is not IEnumerable enumerable)
            throw new InvalidOperationException(
                $"Property '{propertyName}' expects value of declared type {descriptor.DeclaredType}.");

        var list = new List<object?>();
        foreach (var item in enumerable)
            list.Add(CoerceNestedList(propertyName, descriptor, item, level + 1));

        if (level < descriptor.Dimensions.Count && descriptor.Dimensions[level] is int length && list.Count != length)
            throw new InvalidOperationException(
                $"Property '{propertyName}' of type {descriptor.DeclaredType} expects {length} elements " +
                $"but got {list.Count}.");
        return list;
    }

    /// <summary>
    /// Parses a list element given as text, such as one read from a CSV cell, as the declared element
    /// type. Text that is not a value of that type is an error rather than a guess.
    /// </summary>
    private static object? ParseLeafText(string propertyName, DeclaredTypeDescriptor descriptor, string text)
    {
        var s = text.Trim();
        var invariant = CultureInfo.InvariantCulture;
        object? parsed = descriptor.LeafType switch
        {
            LogicalTypeID.BOOL => bool.TryParse(s, out var b) ? b : null,
            LogicalTypeID.INT64 or LogicalTypeID.SERIAL => long.TryParse(s, NumberStyles.Integer, invariant, out var l) ? l : null,
            LogicalTypeID.INT32 => int.TryParse(s, NumberStyles.Integer, invariant, out var i) ? i : null,
            LogicalTypeID.INT16 => short.TryParse(s, NumberStyles.Integer, invariant, out var h) ? h : null,
            LogicalTypeID.INT8 => sbyte.TryParse(s, NumberStyles.Integer, invariant, out var sb) ? sb : null,
            LogicalTypeID.UINT64 => ulong.TryParse(s, NumberStyles.Integer, invariant, out var ul) ? ul : null,
            LogicalTypeID.UINT32 => uint.TryParse(s, NumberStyles.Integer, invariant, out var ui) ? ui : null,
            LogicalTypeID.UINT16 => ushort.TryParse(s, NumberStyles.Integer, invariant, out var us) ? us : null,
            LogicalTypeID.UINT8 => byte.TryParse(s, NumberStyles.Integer, invariant, out var ub) ? ub : null,
            LogicalTypeID.DOUBLE => double.TryParse(s, NumberStyles.Float, invariant, out var d) ? d : null,
            LogicalTypeID.FLOAT => float.TryParse(s, NumberStyles.Float, invariant, out var f) ? f : null,
            LogicalTypeID.DATE => DateOnly.TryParse(s, invariant, DateTimeStyles.None, out var date) ? date.ToString("yyyy-MM-dd", invariant) : null,
            LogicalTypeID.TIMESTAMP => DateTime.TryParse(s, invariant, DateTimeStyles.RoundtripKind, out _) ? s : null,
            LogicalTypeID.UUID => Guid.TryParse(s, out var g) ? g.ToString("D") : null,
            _ => CoerceLeafValue(descriptor.LeafType, s)
        };
        return parsed ?? throw new InvalidOperationException(
            $"Property '{propertyName}' of type {descriptor.DeclaredType}: '{s}' is not a valid {descriptor.LeafType} value.");
    }

    private static object? CoerceLeafValue(LogicalTypeID leafType, object? value)
    {
        if (value is null)
            return null;

        return leafType switch
        {
            LogicalTypeID.FLOAT => (float)TypeCoercionHelper.ToDouble(value),
            LogicalTypeID.DOUBLE => TypeCoercionHelper.ToDouble(value),
            LogicalTypeID.INT64 => TypeCoercionHelper.ToInt64(value),
            LogicalTypeID.INT32 => checked((int)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.INT16 => checked((short)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.INT8 => checked((sbyte)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.UINT64 => checked((ulong)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.UINT32 => checked((uint)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.UINT16 => checked((ushort)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.UINT8 => checked((byte)TypeCoercionHelper.ToInt64(value)),
            LogicalTypeID.BOOL => TypeCoercionHelper.ToBool(value),
            LogicalTypeID.STRING => TypeCoercionHelper.ToBogDbString(value) ?? string.Empty,
            _ => TypeCoercionHelper.Normalize(value)
        };
    }
}
