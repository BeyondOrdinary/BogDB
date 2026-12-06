using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Common;
using BogDb.Core.Extension;

namespace BogDb.Core.Function.Sequence;

/// <summary>
/// Sequence counters for one database: name → current value.
/// Each <see cref="Main.BogDatabase"/> owns one store, so databases in the same
/// process never see or advance each other's sequences. State is in memory only
/// and starts empty each time a database is opened.
/// </summary>
internal sealed class SequenceStore
{
    private readonly ConcurrentDictionary<string, long> _values =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Increments the sequence (creating it at 1 on first use) and returns the new value.</summary>
    public long NextVal(string name) => _values.AddOrUpdate(name, 1L, (_, prev) => prev + 1L);

    /// <summary>Returns the current value, or null if the sequence has never been advanced or set.</summary>
    public long? CurrVal(string name) => _values.TryGetValue(name, out var value) ? value : null;

    /// <summary>Sets the sequence's current value (creating it if needed) and returns it.</summary>
    public long SetVal(string name, long value)
    {
        _values[name] = value;
        return value;
    }

    /// <summary>All sequences in this store with their current values, ordered by name.</summary>
    public IReadOnlyList<(string Name, long CurrentValue)> Snapshot()
        => _values
            .Select(kvp => (kvp.Key, kvp.Value))
            .OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>
/// Sequence functions: nextval(name), currval(name), setval(name, value).
/// Sequences are auto-created on first nextval/setval; DDL (CREATE SEQUENCE) is not yet wired.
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
        registry.RegisterContextAware("nextval", (_, a, _) =>
            a.Length < 1 ? null : store.NextVal(SequenceName(a[0])));

        // currval(seqName) — current value without incrementing; null before first use
        registry.RegisterContextAware("currval", (_, a, _) =>
            a.Length < 1 ? null : store.CurrVal(SequenceName(a[0])));

        // setval(seqName, value) — reset sequence counter
        registry.RegisterContextAware("setval", (_, a, _) =>
            a.Length < 2 ? null : store.SetVal(SequenceName(a[0]), TypeCoercionHelper.ToInt64(a[1])));
    }

    private static string SequenceName(object? arg) => TypeCoercionHelper.ToBogDbString(arg) ?? string.Empty;
}
