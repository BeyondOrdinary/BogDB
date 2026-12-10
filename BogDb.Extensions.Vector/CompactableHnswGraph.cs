using System.Collections.Immutable;

namespace BogDb.Extensions.Vector;

// The registry holds gate while publishing a commit. Readers continue using Current until
// the replacement contains the captured rows and all writes since capture.
internal sealed class CompactableHnswGraph(HnswGraph graph, Func<HnswGraph> create)
{
    internal HnswGraph Current { get; private set; } = graph;
    internal Task? Compaction { get; private set; }
    private List<Change>? _pending;
    private readonly record struct Change(object? PreviousId, IndexedVector? Next)
    {
        internal void Apply(HnswGraph target)
        {
            if (PreviousId != null) target.Remove(PreviousId);
            if (Next != null) target.Insert(Next.Values, Next.Id);
        }
    }

    internal void Apply(object? previousId, IndexedVector? next,
        ImmutableDictionary<object, IndexedVector> visible, object gate)
    {
        var change = new Change(previousId, next);
        change.Apply(Current);
        if (_pending != null)
        {
            _pending.Add(change);
            return;
        }
        if (Current.Count - Current.LiveCount < Math.Max(256, (Current.LiveCount + 1) / 2))
            return;

        _pending = [];
        Compaction = Task.Run(() => Rebuild(visible, gate));
    }

    private void Rebuild(ImmutableDictionary<object, IndexedVector> visible, object gate)
    {
        try
        {
            var replacement = create();
            foreach (var row in visible.Values)
                replacement.Insert(row.Values, row.Id);

            while (true)
            {
                List<Change> batch;
                lock (gate)
                {
                    if (_pending!.Count == 0)
                    {
                        Current = replacement;
                        _pending = null;
                        return;
                    }
                    batch = _pending;
                    _pending = [];
                }
                foreach (var change in batch) change.Apply(replacement);
            }
        }
        catch
        {
            // A derived-index rebuild failed. The foreground graph already includes
            // every commit. A later mutation can schedule another compaction.
            lock (gate) _pending = null;
            throw;
        }
    }
}
