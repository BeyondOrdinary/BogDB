using System.Collections.Immutable;
using BogDb.Core.Catalog;
using BogDb.Core.Main;
using BogDb.Core.Transaction;

namespace BogDb.Extensions.Vector;

internal sealed record IndexedVector(object Key, object Id, float[] Values)
{
    public float Norm { get; } = MathF.Sqrt(SimilaritySearch.Dot(Values, Values));
}

// The immutable tree can be searched at any retained snapshot. A sparse overlay replaces
// its changed rows. Going backwards across a commit restores its first value for each key.
internal sealed class VectorSnapshotIndex
{
    private ImmutableDictionary<object, IndexedVector> _current;
    private Dictionary<object, IndexedVector?> _changed = new();
    private Dictionary<object, IndexedVector?>? _duringBuild;
    internal Task? RebuildTask { get; private set; }
    private readonly Func<IndexedVector[], VectorTree> _build;
    private readonly LinkedList<Revision> _history = new();
    private VectorTree _tree;
    private sealed record Revision(ulong Timestamp, Dictionary<object, IndexedVector?> Before);
    internal ulong BuiltAt { get; }
    internal bool PrimaryKeysMatch { get; private set; }
    internal ImmutableDictionary<object, IndexedVector> Current => _current;
    internal int Count => _current.Count;
    internal object? GetExternalId(object key) => _current.GetValueOrDefault(key)?.Id;
    internal int RetainedRevisions => _history.Count;

    internal VectorSnapshotIndex(IEnumerable<IndexedVector> rows, ulong builtAt, Func<IndexedVector[], VectorTree>? rebuild = null)
    {
        BuiltAt = builtAt;
        _build = rebuild ?? (values => new VectorTree(values));
        _current = rows.ToImmutableDictionary(row => row.Key);
        PrimaryKeysMatch = _current.Values.All(row => Equals(row.Key, row.Id));
        _tree = new VectorTree(_current.Values.ToArray());
    }

    internal static List<IndexedVector> Read(BogDatabase db, VectorIndexDefinition definition, Transaction tx, out long rowCount)
    {
        var rows = new List<IndexedVector>();
        rowCount = 0;
        if (db.Catalog.GetTableCatalogEntry(tx, definition.TableName) is not NodeTableCatalogEntry entry) return rows;
        var primaryKey = HnswIndexBuilder.ResolvePrimaryKeyName(entry);
        foreach (var (key, props) in db.EnumerateVisibleNodeRows(definition.TableName, tx))
        {
            rowCount++;
            if (props.TryGetValue(definition.PropertyName, out var value) && value != null)
                rows.Add(new(key, props.GetValueOrDefault(primaryKey) ?? key, VectorScalarFunctions.ToFloatArray(value)));
        }
        return rows;
    }

    internal void Change(BogDatabase db, Transaction writer, object key, IndexedVector? next, object gate)
    {
        var revision = _history.Last;
        if (revision == null || revision.Value.Timestamp != writer.CommitTS)
        {
            var added = _history.AddLast(new Revision(writer.CommitTS, new()));
            db.TransactionManager.RetireIndexVersion(writer, () => { lock (gate) _history.Remove(added); });
            revision = added;
        }
        revision.Value.Before.TryAdd(key, _current.GetValueOrDefault(key));
        if (next == null) _current = _current.Remove(key);
        else
        {
            _current = _current.SetItem(key, next);
            PrimaryKeysMatch &= Equals(key, next.Id);
        }
        _changed[key] = next;
        if (_duringBuild != null) _duringBuild[key] = next;
        else if (_changed.Count >= Math.Max(256, _current.Count / 8))
        {
            var captured = _current;
            var changes = _duringBuild = new();
            RebuildTask = Task.Run(() =>
            {
                try
                {
                    var replacement = _build(captured.Values.ToArray());
                    lock (gate)
                    {
                        _tree = replacement;
                        _changed = changes;
                    }
                }
                finally
                {
                    lock (gate) _duringBuild = null;
                }
            });
        }
    }

    internal List<HnswGraph.SearchResult> Search(ulong timestamp, string metric, float[] query, int k)
    {
        var overlay = _changed;
        if (_history.Last is { } last && last.Value.Timestamp > timestamp)
        {
            overlay = new(_changed);
            for (var node = last; node != null && node.Value.Timestamp > timestamp; node = node.Previous)
                foreach (var (key, before) in node.Value.Before) overlay[key] = before;
        }
        return _tree.Search(_current, overlay, metric, query, k);
    }
}

// Median splits form a balanced tree. Bounds use the same float arithmetic as the
// corresponding exact scores. Ties must visit both children for ordinal ID ordering.
internal sealed class VectorTree
{
    private sealed class Box
    {
        internal required float[] Min, Max;
        internal float MinNorm = float.PositiveInfinity, MaxNorm;
        internal int Start, End;
        internal Box? Left, Right;
    }

    // Leaves retain keys only. Retirement can release an old embedding even before the next tree build.
    private readonly object[] _keys;
    private readonly Box? _root;

    internal VectorTree(IndexedVector[] rows)
    {
        if (rows.Length > 0 && rows[0].Values.Length > 0 &&
            rows.All(r => r.Values.Length == rows[0].Values.Length && float.IsFinite(r.Norm)))
            _root = Build(rows, 0, rows.Length, rows[0].Values.Length);
        _keys = Array.ConvertAll(rows, row => row.Key);
    }

    private static Box Build(IndexedVector[] rows, int start, int end, int dimensions)
    {
        var box = new Box { Start = start, End = end, Min = (float[])rows[start].Values.Clone(),
            Max = (float[])rows[start].Values.Clone() };
        for (int i = start; i < end; i++)
        {
            var row = rows[i];
            box.MinNorm = Math.Min(box.MinNorm, row.Norm);
            box.MaxNorm = Math.Max(box.MaxNorm, row.Norm);
            for (int d = 0; d < dimensions; d++)
            {
                box.Min[d] = Math.Min(box.Min[d], row.Values[d]);
                box.Max[d] = Math.Max(box.Max[d], row.Values[d]);
            }
        }
        if (end - start <= 32) return box;
        int axis = 0;
        for (int d = 1; d < dimensions; d++)
            if (box.Max[d] - box.Min[d] > box.Max[axis] - box.Min[axis]) axis = d;
        Array.Sort(rows, start, end - start, Comparer<IndexedVector>.Create((a,b) => a.Values[axis].CompareTo(b.Values[axis])));
        int middle = start + (end - start) / 2;
        box.Left = Build(rows, start, middle, dimensions);
        box.Right = Build(rows, middle, end, dimensions);
        return box;
    }

    internal List<HnswGraph.SearchResult> Search(IReadOnlyDictionary<object, IndexedVector> current, Dictionary<object, IndexedVector?> overlay, string metric, float[] query, int k)
    {
        var worstFirst = Comparer<(double Distance, string? Id)>.Create((a,b) =>
        {
            int order = b.Distance.CompareTo(a.Distance);
            return order != 0 ? order : StringComparer.Ordinal.Compare(b.Id, a.Id);
        });
        var best = new PriorityQueue<IndexedVector, (double Distance, string? Id)>(worstFirst);
        float queryNorm = MathF.Sqrt(SimilaritySearch.Dot(query, query));
        var corner = new float[query.Length];

        void Consider(IndexedVector row)
        {
            if (row.Values.Length != query.Length) throw new ArgumentException("Vectors must have the same length.");
            double distance = metric == "cosine" ? 1d - Cosine(query, row) : VectorMetric.Distance(metric, query, row.Values);
            if (best.Count == k && best.TryPeek(out _, out var limit) && distance.CompareTo(limit.Distance) > 0) return;
            var priority = (distance, row.Id.ToString());
            if (best.Count < k) best.Enqueue(row, priority);
            else best.EnqueueDequeue(row, priority);
        }

        float Cosine(float[] q, IndexedVector row) => queryNorm == 0 || row.Norm == 0 ? 0 :
            SimilaritySearch.Dot(q, row.Values) / (queryNorm * row.Norm);

        double LowerBound(Box box)
        {
            if (metric == "l2")
            {
                float sum = 0;
                for (int i = 0; i < query.Length; i++)
                {
                    float delta = query[i] - Math.Clamp(query[i], box.Min[i], box.Max[i]);
                    sum += delta * delta;
                }
                return MathF.Sqrt(sum);
            }
            // The query-facing corner bounds every dot product in this box. For cosine,
            // a positive numerator uses the smallest norm and a negative one the largest.
            for (int i = 0; i < query.Length; i++) corner[i] = query[i] < 0 ? box.Min[i] : box.Max[i];
            if (metric == "dotproduct") return VectorMetric.Distance(metric, query, corner);
            if (queryNorm == 0 || box.MaxNorm == 0) return 1;
            float dot = SimilaritySearch.Dot(query, corner);
            if (box.MinNorm == 0 || !float.IsFinite(queryNorm * box.MaxNorm)) return double.NegativeInfinity;
            return 1d - dot / (queryNorm * (dot >= 0 ? box.MinNorm : box.MaxNorm));
        }

        void Visit(Box box, double bound)
        {
            if (best.Count == k && best.TryPeek(out _, out var limit) && bound > limit.Distance) return;
            if (box.Left == null)
            {
                for (int i = box.Start; i < box.End; i++)
                    if (!overlay.ContainsKey(_keys[i]) && current.TryGetValue(_keys[i], out var row)) Consider(row);
                return;
            }
            var right = box.Right!;
            double leftBound = LowerBound(box.Left), rightBound = LowerBound(right);
            if (leftBound <= rightBound) { Visit(box.Left, leftBound); Visit(right, rightBound); }
            else { Visit(right, rightBound); Visit(box.Left, leftBound); }
        }

        foreach (var row in overlay.Values) if (row != null) Consider(row);
        if (_root != null && _root.Min.Length == query.Length && float.IsFinite(queryNorm))
            Visit(_root, double.NegativeInfinity);
        else
            foreach (var key in _keys)
                if (!overlay.ContainsKey(key) && current.TryGetValue(key, out var row)) Consider(row);
        var results = new List<HnswGraph.SearchResult>(best.Count);
        while (best.TryDequeue(out var row, out var priority))
            results.Add(new(-1, priority.Distance, row.Id, row.Values));
        results.Reverse();
        return results;
    }
}
