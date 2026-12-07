using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace BogDb.Core.Common;

internal sealed class StructuralValueComparer : IEqualityComparer<object?>
{
    public static StructuralValueComparer Instance { get; } = new();

    public new bool Equals(object? x, object? y)
        => AreEqual(x, y);

    public int GetHashCode(object obj)
        => GetStructuralHashCode(obj);

    public static bool AreEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;

        left = TypeCoercionHelper.Normalize(left);
        right = TypeCoercionHelper.Normalize(right);

        if (left is Main.RelationshipValue || right is Main.RelationshipValue)
            return left is Main.RelationshipValue a && right is Main.RelationshipValue b && a.Row == b.Row;

        if (TryAsDictionary(left, out var leftEntries) && TryAsDictionary(right, out var rightEntries))
        {
            if (leftEntries.Count != rightEntries.Count)
                return false;

            for (var i = 0; i < leftEntries.Count; i++)
            {
                if (!string.Equals(leftEntries[i].Key, rightEntries[i].Key, StringComparison.Ordinal))
                    return false;
                if (!AreEqual(leftEntries[i].Value, rightEntries[i].Value))
                    return false;
            }

            return true;
        }

        if (TryAsSequence(left, out var leftItems) && TryAsSequence(right, out var rightItems))
        {
            if (leftItems.Count != rightItems.Count)
                return false;

            for (var i = 0; i < leftItems.Count; i++)
            {
                if (!AreEqual(leftItems[i], rightItems[i]))
                    return false;
            }

            return true;
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            // Compare exactly as decimal when both fit (all integer types, and finite in-range floats).
            if (TryGetExactNumeric(left, out var leftNumber) && TryGetExactNumeric(right, out var rightNumber))
                return leftNumber == rightNumber;

            // A float/double that decimal cannot hold — magnitude past ~7.9e28, or NaN/Infinity — falls
            // back to a double comparison rather than overflowing Convert.ToDecimal. Equals (not ==) so
            // two NaNs compare equal, keeping DISTINCT/MERGE from crashing on extreme or non-finite values.
            return TypeCoercionHelper.ToDouble(left).Equals(TypeCoercionHelper.ToDouble(right));
        }

        return object.Equals(left, right);
    }

    public static int GetStructuralHashCode(object? value)
    {
        if (value is null)
            return 0;

        value = TypeCoercionHelper.Normalize(value);

        if (value is Main.RelationshipValue rel)
            return rel.Row.GetHashCode();

        if (TryAsDictionary(value, out var entries))
        {
            var hash = new HashCode();
            hash.Add(0xD1C710A);
            foreach (var entry in entries)
            {
                hash.Add(entry.Key, StringComparer.Ordinal);
                hash.Add(GetStructuralHashCode(entry.Value));
            }
            return hash.ToHashCode();
        }

        if (TryAsSequence(value, out var items))
        {
            var hash = new HashCode();
            hash.Add(0x51F15EED);
            foreach (var item in items)
                hash.Add(GetStructuralHashCode(item));
            return hash.ToHashCode();
        }

        if (IsNumeric(value))
        {
            // Mirror AreEqual: a decimal-representable value hashes as decimal; an extreme/non-finite
            // float or double hashes as double. Values on the two paths can never compare equal (their
            // magnitudes differ), so hash/equality stay consistent.
            return TryGetExactNumeric(value, out var number)
                ? number.GetHashCode()
                : TypeCoercionHelper.ToDouble(value).GetHashCode();
        }

        return value.GetHashCode();
    }

    private static bool TryAsSequence(object value, out IReadOnlyList<object?> items)
    {
        if (value is string || value is byte[] || value is IDictionary ||
            value is IEnumerable<KeyValuePair<string, object?>> ||
            value is IEnumerable<KeyValuePair<object?, object?>> ||
            value is not IEnumerable enumerable)
        {
            items = Array.Empty<object?>();
            return false;
        }

        if (value is IReadOnlyList<object?> readOnlyList)
        {
            items = readOnlyList;
            return true;
        }

        if (value is List<object?> typedList)
        {
            items = typedList;
            return true;
        }

        var materialized = new List<object?>();
        foreach (var item in enumerable)
            materialized.Add(item);
        items = materialized;
        return true;
    }

    private static bool TryAsDictionary(object value, out IReadOnlyList<KeyValuePair<string, object?>> items)
    {
        if (value is IEnumerable<KeyValuePair<string, object?>> stringPairs)
        {
            items = stringPairs
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value))
                .ToArray();
            return true;
        }

        if (value is IEnumerable<KeyValuePair<object?, object?>> objectPairs)
        {
            items = objectPairs
                .Select(pair => new KeyValuePair<string, object?>(
                    TypeCoercionHelper.ToBogDbString(pair.Key) ?? string.Empty,
                    pair.Value))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToArray();
            return true;
        }

        if (value is IDictionary dictionary)
        {
            var list = new List<KeyValuePair<string, object?>>();
            foreach (DictionaryEntry entry in dictionary)
            {
                list.Add(new KeyValuePair<string, object?>(
                    TypeCoercionHelper.ToBogDbString(entry.Key) ?? string.Empty,
                    entry.Value));
            }

            items = list.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
            return true;
        }

        items = Array.Empty<KeyValuePair<string, object?>>();
        return false;
    }

    private static bool IsNumeric(object value)
        => TypeCoercionHelper.Normalize(value)
            is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    // Represents an integer/decimal value, or a finite in-range float/double, exactly as decimal. Returns
    // false for a float/double that decimal cannot hold — |x| beyond ~7.9228e28, or NaN/±Infinity — instead
    // of throwing OverflowException the way Convert.ToDecimal does.
    private static bool TryGetExactNumeric(object value, out decimal numeric)
    {
        switch (TypeCoercionHelper.Normalize(value))
        {
            case byte byteValue:
                numeric = byteValue;
                return true;
            case sbyte sbyteValue:
                numeric = sbyteValue;
                return true;
            case short shortValue:
                numeric = shortValue;
                return true;
            case ushort ushortValue:
                numeric = ushortValue;
                return true;
            case int intValue:
                numeric = intValue;
                return true;
            case uint uintValue:
                numeric = uintValue;
                return true;
            case long longValue:
                numeric = longValue;
                return true;
            case ulong ulongValue:
                numeric = ulongValue;
                return true;
            case decimal decimalValue:
                numeric = decimalValue;
                return true;
            case float floatValue:
                if (!float.IsFinite(floatValue)) { numeric = default; return false; }
                try { numeric = (decimal)floatValue; return true; }
                catch (OverflowException) { numeric = default; return false; }
            case double doubleValue:
                if (!double.IsFinite(doubleValue)) { numeric = default; return false; }
                try { numeric = (decimal)doubleValue; return true; }
                catch (OverflowException) { numeric = default; return false; }
            default:
                numeric = default;
                return false;
        }
    }
}
