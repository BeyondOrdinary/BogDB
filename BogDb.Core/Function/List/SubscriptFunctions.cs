using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BogDb.Core.Common;

namespace BogDb.Core.Function.List;

/// <summary>
/// The Cypher subscript (<c>x[i]</c>) and slice (<c>x[a..b]</c>, <c>x[a:b]</c>) operators, and
/// field access on map values (<c>m.key</c>), with Kùzu's semantics. Kùzu parses <c>x[i]</c> to
/// LIST_EXTRACT, <c>x[a..b]</c> to LIST_SLICE and <c>m.key</c> to STRUCT_EXTRACT. The binder here
/// does not type lists, maps and strings, so the checks Kùzu makes when binding are made on the
/// values at run time, with Kùzu's error messages.
/// </summary>
internal static class SubscriptFunctions
{
    /// <summary><c>__subscript(container, position)</c>: the parser's name for <c>x[i]</c>.</summary>
    internal const string Subscript = "__subscript";

    /// <summary>
    /// <c>__slice(container, start, end)</c>: the parser's name for <c>x[start..end]</c>.
    /// An omitted start is passed as 1 and an omitted end as -1, as in Kùzu.
    /// </summary>
    internal const string Slice = "__slice";

    internal static bool IsInternal(string name) => name.StartsWith("__", StringComparison.Ordinal);

    internal static void Register(IDictionary<string, Func<object?[], object?>> r)
    {
        r[Subscript] = a => Extract(a, "LIST_EXTRACT");
        r[Slice] = SliceArguments;
    }

    internal static object? SliceArguments(object?[] args)
        => args.Length == 3 ? SliceOf(args[0], args[1], args[2]) : throw Mismatch("LIST_SLICE", SliceSignatures, args);

    private static object? NormalizePosition(object? value)
        => value is ushort position ? (long)position : TypeCoercionHelper.Normalize(value);

    // Kùzu's signatures, in the order its "did not receive correct arguments" message lists them.
    private static readonly string[] ExtractSignatures =
        ["(LIST,INT64) -> ANY", "(STRING,INT64) -> STRING", "(ARRAY,INT64) -> ANY"];

    private static readonly string[] StructExtractSignatures =
        ["(STRUCT,STRING) -> ANY", "(NODE,STRING) -> ANY", "(REL,STRING) -> ANY"];

    /// <summary>
    /// Kùzu parity: <c>receiver.key</c> needs a node, relationship or struct (a map here).
    /// Same message as Kùzu's ExpressionUtil::validateDataType.
    /// </summary>
    internal static void ValidateFieldReceiver(string receiver, object? value)
    {
        value = TypeCoercionHelper.Normalize(value);
        if (value != null && value is not IDictionary)
            throw new InvalidOperationException(
                $"{receiver} has data type {TypeName(value)} but (NODE,REL,STRUCT,ANY) was expected.");
    }

    private static readonly string[] SliceSignatures =
        ["(LIST,INT64,INT64) -> LIST", "(ARRAY,INT64,INT64) -> LIST", "(STRING,INT64,INT64) -> STRING"];

    /// <summary>
    /// <paramref name="arguments"/> as passed to <paramref name="function"/> (LIST_EXTRACT or its
    /// alias LIST_ELEMENT, named as Kùzu names it in errors): exactly a container and a position.
    /// </summary>
    internal static object? Extract(object?[] arguments, string function)
    {
        if (arguments.Length != 2)
            throw Mismatch(function, ExtractSignatures, arguments);
        return Extract(arguments[0], arguments[1], function);
    }

    /// <summary>
    /// Kùzu parity: LIST_EXTRACT (src/include/function/list/functions/list_extract_function.h).
    /// Lists: a 1-based position, negative from the end; 0 and positions past either end fail.
    /// Strings: the character at the position; 0 or past the end gives '', and a negative position
    /// past the start gives the first character. Anything else, or a non-integer position, fails.
    /// A null list or position gives null.
    /// </summary>
    internal static object? Extract(object? container, object? position, string function = "LIST_EXTRACT")
    {
        container = TypeCoercionHelper.Normalize(container);
        position = NormalizePosition(position);
        if ((container != null && container is not string && !IsList(container)) ||
            (position != null && position is not long))
        {
            throw Mismatch(function, ExtractSignatures, container, position);
        }

        if (container == null || position == null) return null;
        var pos = (long)position;

        if (container is string text)
        {
            var characters = Characters(text);
            var count = characters.Length;
            if (pos == 0 || pos > count || count == 0) return string.Empty;
            var index = pos > 0 ? pos : System.Math.Max(count + pos, 0) + 1;
            return characters[index - 1];
        }

        var list = (IList)(container as IList ?? ((IEnumerable)container).Cast<object?>().ToList());
        if (pos == 0)
            throw new InvalidOperationException("List extract takes 1-based position.");
        if (pos > list.Count || pos < -list.Count)
            throw new InvalidOperationException(
                $"list_extract(list, index): index={pos.ToString(CultureInfo.InvariantCulture)} is out of range.");
        return TypeCoercionHelper.Normalize(list[(int)(pos > 0 ? pos - 1 : list.Count + pos)]);
    }

    /// <summary>
    /// Kùzu parity: LIST_SLICE (src/function/list/list_slice_function.cpp). The part of a list or
    /// string from <paramref name="start"/> to <paramref name="end"/>, both 1-based and inclusive;
    /// negative bounds count from the end, and out-of-range bounds are clamped. Anything but a list
    /// or string, or a non-integer bound, fails. A null argument gives null.
    /// </summary>
    internal static object? SliceOf(object? container, object? start, object? end)
    {
        container = TypeCoercionHelper.Normalize(container);
        start = NormalizePosition(start);
        end = NormalizePosition(end);
        if ((container != null && container is not string && !IsList(container)) ||
            (start != null && start is not long) || (end != null && end is not long))
        {
            throw Mismatch("LIST_SLICE", SliceSignatures, container, start, end);
        }

        if (container == null || start == null || end == null) return null;

        if (container is string text)
        {
            var characters = Characters(text);
            var (offset, length) = Range((long)start, (long)end, characters.Length);
            return string.Concat(characters.Skip(offset).Take(length));
        }

        var list = ((IEnumerable)container).Cast<object?>().ToList();
        var (from, count) = Range((long)start, (long)end, list.Count);
        return list.GetRange(from, count).Select(TypeCoercionHelper.Normalize).ToList();
    }

    /// <summary>
    /// Kùzu parity: STRUCT_EXTRACT, which finds a field by name ignoring case. An exact match
    /// wins. A present field may hold null.
    /// </summary>
    internal static object? GetField(object? container, string name)
    {
        switch (TypeCoercionHelper.Normalize(container))
        {
            case IDictionary<string, object?> byName:
                if (byName.TryGetValue(name, out var exact))
                    return TypeCoercionHelper.Normalize(exact);
                foreach (var pair in byName)
                {
                    if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                        return TypeCoercionHelper.Normalize(pair.Value);
                }
                throw MissingField(name);

            case IDictionary dictionary:
                object? caseless = null;
                var foundCaseless = false;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key is not string key) continue;
                    if (string.Equals(key, name, StringComparison.Ordinal))
                        return TypeCoercionHelper.Normalize(entry.Value);
                    if (!foundCaseless && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                    {
                        caseless = entry.Value;
                        foundCaseless = true;
                    }
                }
                return foundCaseless ? TypeCoercionHelper.Normalize(caseless) : throw MissingField(name);

            case null:
                return null;
            default:
                throw Mismatch("STRUCT_EXTRACT", StructExtractSignatures, container, name);
        }
    }

    internal static InvalidOperationException MissingField(string name)
        => new($"Invalid struct field name: {name}.");

    private static bool IsList(object value)
        => value is IEnumerable and not string and not byte[] and not IDictionary
           && value is not IEnumerable<KeyValuePair<object?, object?>>;

    /// <summary>Kùzu counts a string's characters as grapheme clusters (utf8proc).</summary>
    private static string[] Characters(string text)
    {
        var characters = new List<string>(text.Length);
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
            characters.Add(elements.GetTextElement());
        return characters.ToArray();
    }

    /// <summary>Kùzu parity: normalizeIndices in src/function/list/list_slice_function.cpp.</summary>
    private static (int Offset, int Length) Range(long from, long to, int count)
    {
        if (from < 0) from = count + from + 1;
        if (from <= 0) from = 1;
        if (to < 0) to = count + to + 1;
        if (to > count) to = count;
        return to < from ? (0, 0) : ((int)from - 1, (int)(to - from + 1));
    }

    /// <summary>Kùzu's BuiltInFunctionsUtils::getFunctionMatchFailureMsg.</summary>
    private static InvalidOperationException Mismatch(string function, string[] signatures, params object?[] arguments)
    {
        var padding = new string(' ', "Expected: ".Length);
        var message = $"Function {function} did not receive correct arguments:\n" +
                      $"Actual:   ({string.Join(",", arguments.Select(TypeName))})\n" +
                      $"Expected: {string.Join("\n" + padding, signatures)}";
        return new InvalidOperationException(message);
    }

    /// <summary>A runtime value's type, written as Kùzu writes logical types.</summary>
    internal static string TypeName(object? value)
    {
        value = TypeCoercionHelper.Normalize(value);
        switch (value)
        {
            case null:
                return "ANY";
            case Main.RelationshipValue:
                return "REL";
            case string:
                return "STRING";
            case byte[]:
                return "BLOB";
            case IDictionary fields:
                var names = new List<string>();
                foreach (DictionaryEntry entry in fields)   // IDictionary's enumerator yields DictionaryEntry
                    names.Add($"{entry.Key} {TypeName(entry.Value)}");
                return "STRUCT(" + string.Join(", ", names) + ")";
            case IEnumerable<KeyValuePair<object?, object?>> pairs:
                var first = pairs.Cast<KeyValuePair<object?, object?>?>().FirstOrDefault();
                return $"MAP({TypeName(first?.Key)}, {TypeName(first?.Value)})";
            case IEnumerable items:
                return TypeName(items.Cast<object?>().FirstOrDefault(item => item != null)) + "[]";
            default:
                return Main.QueryResult.QueryResult.InferLogicalTypeForMetadata(value).ToString();
        }
    }
}
