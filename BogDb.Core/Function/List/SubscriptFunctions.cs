using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Common;

namespace BogDb.Core.Function.List;

/// <summary>
/// The Cypher subscript (<c>x[i]</c>, <c>m['key']</c>), slice (<c>x[a..b]</c>, <c>x[a:b]</c>)
/// and map property (<c>m.key</c>) operators. The binder does not type lists, maps and strings,
/// so these dispatch on the value they receive at run time.
/// Positions follow <c>list_extract</c> and <c>list_slice</c>: 1-based, negative positions count
/// from the end, and a slice includes its end position.
/// </summary>
internal static class SubscriptFunctions
{
    /// <summary><c>__subscript(container, keyOrPosition)</c>: the parser's name for <c>x[i]</c>.</summary>
    internal const string Subscript = "__subscript";

    /// <summary>
    /// <c>__slice(container, start[, end])</c>: the parser's name for <c>x[start..end]</c>.
    /// An omitted start is passed as 1; an omitted end is left out, meaning "to the end".
    /// </summary>
    internal const string Slice = "__slice";

    internal static bool IsInternal(string name) => name.StartsWith("__", StringComparison.Ordinal);

    internal static void Register(IDictionary<string, Func<object?[], object?>> r)
    {
        r[Subscript] = a => a.Length < 2 ? null : Extract(a[0], a[1]);
        r[Slice] = a => a.Length < 2 ? null : SliceOf(a[0], a[1], a.Length > 2, a.Length > 2 ? a[2] : null);
    }

    /// <summary>
    /// The value at <paramref name="key"/>: a map entry (null when the key is missing), or the
    /// element or character at a 1-based position of a list or string (null when out of range).
    /// </summary>
    internal static object? Extract(object? container, object? key)
    {
        container = TypeCoercionHelper.Normalize(container);
        key = TypeCoercionHelper.Normalize(key);
        if (container == null || key == null) return null;

        if (IsMap(container))
            return LookUp(container, key);

        if (!TryGetPosition(key, out var position)) return null;

        if (container is string text)
        {
            var offset = Offset(position, text.Length);
            return offset < 0 ? null : text[offset].ToString();
        }

        if (container is IEnumerable sequence)
        {
            var list = sequence as IList ?? sequence.Cast<object?>().ToList();
            var offset = Offset(position, list.Count);
            return offset < 0 ? null : TypeCoercionHelper.Normalize(list[offset]);
        }

        return null;
    }

    /// <summary>True for the shapes a map, struct, node or relationship takes at run time.</summary>
    internal static bool IsMap(object? value)
        => value is IDictionary || value is IEnumerable<KeyValuePair<object?, object?>>;

    /// <summary>The value stored under <paramref name="key"/>, or null when there is none.</summary>
    internal static object? LookUp(object map, object? key)
    {
        key = TypeCoercionHelper.Normalize(key);
        if (key == null) return null;

        switch (map)
        {
            case IDictionary<string, object?> byName:
                return key is string name && byName.TryGetValue(name, out var named)
                    ? TypeCoercionHelper.Normalize(named)
                    : null;

            case IDictionary dictionary:
                if (dictionary.Contains(key))
                    return TypeCoercionHelper.Normalize(dictionary[key]);
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (Equals(TypeCoercionHelper.Normalize(entry.Key), key))
                        return TypeCoercionHelper.Normalize(entry.Value);
                }
                return null;

            case IEnumerable<KeyValuePair<object?, object?>> pairs:
                foreach (var pair in pairs)
                {
                    if (Equals(TypeCoercionHelper.Normalize(pair.Key), key))
                        return TypeCoercionHelper.Normalize(pair.Value);
                }
                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// The part of a list or string from <paramref name="start"/> to <paramref name="end"/>,
    /// both 1-based and inclusive. Out-of-range bounds are clamped; a null bound gives null.
    /// </summary>
    internal static object? SliceOf(object? container, object? start, bool hasEnd, object? end)
    {
        container = TypeCoercionHelper.Normalize(container);
        if (container == null || IsMap(container)) return null;
        if (!TryGetPosition(TypeCoercionHelper.Normalize(start), out var from)) return null;

        long to = 0;
        if (hasEnd && !TryGetPosition(TypeCoercionHelper.Normalize(end), out to)) return null;

        if (container is string text)
        {
            var (offset, length) = Range(from, hasEnd, to, text.Length);
            return text.Substring(offset, length);
        }

        if (container is IEnumerable sequence)
        {
            var list = sequence.Cast<object?>().ToList();
            var (offset, length) = Range(from, hasEnd, to, list.Count);
            return list.GetRange(offset, length).Select(TypeCoercionHelper.Normalize).ToList();
        }

        return null;
    }

    private static (int Offset, int Length) Range(long from, bool hasEnd, long to, int count)
    {
        if (from < 0) from += count + 1;
        if (from < 1) from = 1;

        if (!hasEnd) to = count;
        else if (to < 0) to += count + 1;
        if (to > count) to = count;

        return to < from ? (0, 0) : ((int)from - 1, (int)(to - from + 1));
    }

    /// <summary>The 0-based offset of a 1-based (or negative, from the end) position, or -1.</summary>
    private static int Offset(long position, int count)
    {
        var offset = position > 0 ? position - 1 : position < 0 ? count + position : -1;
        return offset >= 0 && offset < count ? (int)offset : -1;
    }

    private static bool TryGetPosition(object? value, out long position)
    {
        switch (value)
        {
            case long whole:
                position = whole;
                return true;
            case double real when real == System.Math.Floor(real) && !double.IsInfinity(real):
                position = (long)real;
                return true;
            default:
                position = 0;
                return false;
        }
    }
}
