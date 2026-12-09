using BogDb.Core.Catalog;
using BogDb.Core.Parser;

namespace BogDb.Core.Function.Sequence;

internal sealed record SequenceDefinition(string Name, long Start, long Increment, long Min, long Max,
    bool Cycle, long? Current = null)
{
    public static SequenceDefinition From(CreateSequenceStatement statement)
    {
        long increment = statement.IncrementBy;
        long min = statement.MinValue ?? (increment > 0 ? 1L : long.MinValue);
        long max = statement.MaxValue ?? (increment > 0 ? long.MaxValue : -1L);
        long start = statement.StartWith ?? (increment > 0 ? min : max);
        if (increment == 0)
            throw new InvalidOperationException("SEQUENCE INCREMENT must be nonzero.");
        if (min > max)
            throw new InvalidOperationException("SEQUENCE MAXVALUE should be greater than or equal to MINVALUE.");
        if (start < min || start > max)
            throw new InvalidOperationException("SEQUENCE START value should be between MINVALUE and MAXVALUE.");
        return new(statement.SequenceName, start, increment, min, max, statement.Cycle);
    }

    public long Next()
    {
        if (Current is not long current)
            return Start;
        var next = (Int128)current + Increment;
        if (next >= Min && next <= Max)
            return (long)next;
        if (Cycle)
            return Increment > 0 ? Min : Max;
        throw new InvalidOperationException(Increment > 0
            ? $"nextval: reached maximum value of sequence '{Name}' {Max}"
            : $"nextval: reached minimum value of sequence '{Name}' {Min}");
    }
}

/// <summary>Declared sequences are durable. Implicit nextval/setval counters remain database-local and ephemeral.</summary>
internal sealed class SequenceStore(Catalog.Catalog catalog, bool readOnly)
{
    private readonly Dictionary<string, long> _implicit = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public void Create(Transaction.Transaction tx, SequenceDefinition definition, bool ifNotExists)
    {
        lock (_lock)
        {
            if (catalog.GetSequenceEntry(definition.Name) != null)
            {
                if (ifNotExists) return;
                throw new InvalidOperationException($"{definition.Name} already exists in catalog.");
            }
            if (_implicit.TryGetValue(definition.Name, out var current))
            {
                if (!ifNotExists) throw new InvalidOperationException($"{definition.Name} already exists as an implicit counter.");
                if (current < definition.Min || current > definition.Max)
                    throw new InvalidOperationException($"Current value of {definition.Name} is outside the declared bounds.");
                definition = definition with { Current = current };
            }
            tx.PublishSequenceDefinition = () =>
            {
                lock (_lock)
                {
                    if (_implicit.TryGetValue(definition.Name, out var latest))
                    {
                        if (!ifNotExists || latest < definition.Min || latest > definition.Max)
                            throw new InvalidOperationException($"Implicit counter {definition.Name} changed during sequence creation.");
                        definition = definition with { Current = latest };
                    }
                    catalog.CreateSequenceEntry(tx, new SequenceCatalogEntry(definition));
                    _implicit.Remove(definition.Name);
                }
            };
        }
    }

    public void Drop(Transaction.Transaction tx, string name, bool ifExists)
    {
        lock (_lock)
        {
            if (catalog.GetSequenceEntry(name) != null)
                tx.PublishSequenceDefinition = () =>
                {
                    lock (_lock) catalog.DropSequenceEntry(tx, name);
                };
            else if (_implicit.ContainsKey(name))
                tx.PublishSequenceDefinition = () => { lock (_lock) _implicit.Remove(name); };
            else if (!ifExists)
                throw new InvalidOperationException($"Sequence {name} does not exist.");
        }
    }

    public long NextVal(string name, Transaction.Transaction tx)
    {
        lock (_lock)
        {
            EnsureWritable(tx);
            if (GetDeclared(name) is { } entry)
            {
                return catalog.SetSequenceValue(name, entry.State.Next());
            }
            return _implicit[name] = unchecked(_implicit.GetValueOrDefault(name) + 1L);
        }
    }

    public long? CurrVal(string name)
    {
        lock (_lock)
        {
            if (GetDeclared(name) is { } entry)
                return entry.State.Current ?? throw new InvalidOperationException($"currval: sequence '{name}' has not been advanced.");
            return _implicit.TryGetValue(name, out var value) ? value : null;
        }
    }

    public long SetVal(string name, long value, Transaction.Transaction tx)
    {
        lock (_lock)
        {
            EnsureWritable(tx);
            if (GetDeclared(name) is { } entry)
            {
                if (value < entry.State.Min || value > entry.State.Max)
                    throw new InvalidOperationException($"setval: value is outside the bounds of sequence '{name}'.");
                return catalog.SetSequenceValue(name, value);
            }
            return _implicit[name] = value;
        }
    }

    public IReadOnlyList<SequenceDefinition> Snapshot()
    {
        lock (_lock)
            return catalog.GetSequenceEntries().OfType<SequenceCatalogEntry>().Select(entry => entry.State)
                .Concat(_implicit.Select(pair => new SequenceDefinition(pair.Key, 1, 1, 1, long.MaxValue, false, pair.Value)))
                .OrderBy(sequence => sequence.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private SequenceCatalogEntry? GetDeclared(string name) => catalog.GetSequenceEntry(name) as SequenceCatalogEntry;

    private void EnsureWritable(Transaction.Transaction tx)
    {
        if (tx.IsReadOnly() && !tx.IsAutoCommit)
            throw new InvalidOperationException("Cannot advance a sequence in a read-only transaction.");
        if (readOnly) throw new InvalidOperationException("Database is open in read-only mode.");
    }
}
