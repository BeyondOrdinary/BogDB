using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Common;
using BogDb.Core.Extension;

namespace BogDb.Core.Function.Sequence;

/// <summary>
/// Sequence functions: nextval(name), currval(name), setval(name, value).
/// Undeclared counters are created on first nextval/setval.
///
/// The working implementations are registered per database, as context-aware scalar
/// functions bound to that database's <see cref="SequenceStore"/> (see <see cref="RegisterFor"/>).
/// The global <see cref="FunctionDispatcher"/> only carries the names, so SHOW_FUNCTIONS and
/// function_exists() still list them; called there, with no database, they return null.
/// C++ parity: src/function/sequence/sequence_functions.cpp
/// </summary>
internal static class SequenceFunctions
{
    private static readonly HashSet<string> Names =
        new(StringComparer.OrdinalIgnoreCase) { "nextval", "currval", "setval" };

    /// <summary>
    /// True for functions that read or change sequence state. They depend on the database
    /// and have side effects, so the planner must never evaluate them ahead of execution.
    /// </summary>
    internal static bool IsSequenceFunction(string name) => Names.Contains(name);

    /// <summary>Registers the names in the global dispatcher; without a database they return null.</summary>
    internal static void Register(IDictionary<string, Func<object?[], object?>> r)
    {
        foreach (var name in Names)
            r[name] = _ => null;
    }

    /// <summary>Registers working sequence functions for one database, bound to its store.</summary>
    internal static void RegisterFor(ScalarFunctionRegistry registry, SequenceStore store)
    {
        // nextval(seqName) — increment and return
        registry.RegisterContextAware("nextval", (_, a, context) =>
            a.Length < 1 ? null : store.NextVal(SequenceName(a[0]), context.Transaction));

        // currval(seqName) — current value without incrementing; null before first use
        registry.RegisterContextAware("currval", (_, a, _) =>
            a.Length < 1 ? null : store.CurrVal(SequenceName(a[0])));

        // setval(seqName, value) — reset sequence counter
        registry.RegisterContextAware("setval", (_, a, context) =>
            a.Length < 2 ? null : store.SetVal(SequenceName(a[0]), TypeCoercionHelper.ToInt64(a[1]), context.Transaction));
    }

    private static string SequenceName(object? arg) => TypeCoercionHelper.ToBogDbString(arg) ?? string.Empty;
}
