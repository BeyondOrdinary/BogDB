using System;

namespace BogDb.Core.Common;

/// <summary>
/// Kùzu's null semantics for predicates (src/include/function/boolean/boolean_functions.h): a
/// comparison with a null operand is null, and AND, OR, XOR and NOT follow three-valued logic.
/// A filter keeps a row only when its predicate is true.
/// </summary>
internal static class ThreeValuedLogic
{
    internal static bool IsNull(object? value) => value is null or DBNull;

    /// <summary>
    /// A predicate's truth value: null when unknown. A non-boolean value counts as false, as it
    /// always has in a filter.
    /// </summary>
    internal static bool? Truth(object? value) => value is bool b ? b : IsNull(value) ? null : false;

    internal static object? Box(bool? value) => value.HasValue ? value.Value : null;

    /// <summary>False if either side is false, else null if either is null, else true.</summary>
    internal static bool? And(bool? left, bool? right)
        => left == false || right == false ? false : left == null || right == null ? null : true;

    /// <summary>True if either side is true, else null if either is null, else false.</summary>
    internal static bool? Or(bool? left, bool? right)
        => left == true || right == true ? true : left == null || right == null ? null : false;

    internal static bool? Xor(bool? left, bool? right)
        => left == null || right == null ? null : left.Value ^ right.Value;

    internal static bool? Not(bool? value) => value.HasValue ? !value.Value : null;
}
