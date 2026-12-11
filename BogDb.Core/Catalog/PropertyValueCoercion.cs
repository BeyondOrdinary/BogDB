using System;
using System.Collections;
using System.Collections.Generic;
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
            return TypeCoercionHelper.Normalize(value);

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
            return CoerceLeafValue(descriptor.LeafType, value);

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
