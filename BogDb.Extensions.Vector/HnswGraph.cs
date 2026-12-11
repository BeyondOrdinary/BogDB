using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BogDb.Core.Main;

namespace BogDb.Extensions.Vector;

/// <summary>
/// Hierarchical Navigable Small World (HNSW) graph index for approximate nearest neighbor search.
/// C++ parity: extension/vector/src/index/hnsw_graph.cpp + hnsw_index.cpp
///
/// Algorithm reference: Malkov & Yashunin, "Efficient and robust approximate nearest neighbor
/// using Hierarchical Navigable Small World graphs" (2018).
///
/// Key parameters:
///   M  — max connections per node per layer (default 16)
///   Mmax0 — max connections at layer 0 (default 2*M = 32)
///   efConstruction — search width during construction (default 200)
///   mL — level generation factor = 1/ln(M)
/// </summary>
internal sealed class HnswGraph
{
    private readonly int _M;           // max connections per layer > 0
    private readonly int _Mmax0;       // max connections at layer 0
    // Kùzu lets a list grow 25% past its degree before shrinking it (DEFAULT_DEGREE_THRESHOLD_RATIO).
    private const double LayerZeroShrinkRatio = 1.25;
    private readonly int _layerZeroShrinkThreshold;
    private readonly int _efConstruction;
    private readonly double _mL;       // level multiplier = 1/ln(M)
    private readonly Func<float[], float[], double> _distanceFunc;
    private readonly Random _rng;
    private readonly bool _cosine;

    // Node storage: nodeId → HnswNode
    private readonly List<HnswNode> _nodes = new();
    private SearchWorkspace? _workspace;

    // Tombstoned node IDs (soft-deleted: excluded from results, still traversable for routing) plus the
    // reverse external-id → node-id map that lets incremental delete/update find nodes to tombstone.
    private readonly HashSet<int> _deleted = new();
    private readonly Dictionary<object, List<int>> _externalToNodeIds = new();

    // Entry point (highest-layer node)
    private int _entryPointId = -1;
    private int _maxLevel;

    private int _nextNodeId;

    public HnswGraph(
        int m = 16,
        int efConstruction = 200,
        Func<float[], float[], double>? distanceFunc = null, bool cosine = false, int? seed = null)
    {
        _rng = seed.HasValue ? new Random(seed.Value) : new Random();
        _cosine = cosine;
        _M = m;
        _Mmax0 = 2 * m;
        _layerZeroShrinkThreshold = (int)Math.Ceiling(_Mmax0 * LayerZeroShrinkRatio);
        _efConstruction = efConstruction;
        _mL = 1.0 / Math.Log(m);
        _distanceFunc = distanceFunc ?? SimilaritySearch.SquaredDistance;
    }

    public int Count => _nodes.Count;

    /// <summary>Number of live (non-tombstoned) nodes.</summary>
    public int LiveCount => _nodes.Count - _deleted.Count;

    /// <summary>
    /// Insert a vector into the HNSW graph. Returns the internal node ID assigned.
    /// </summary>
    public int Insert(float[] vector, object? externalId = null)
    {
        var id = _nextNodeId++;
        var level = RandomLevel();
        var node = new HnswNode(id, vector, level, externalId, _cosine);
        _nodes.Add(node);

        if (externalId != null)
        {
            if (!_externalToNodeIds.TryGetValue(externalId, out var ids))
                _externalToNodeIds[externalId] = ids = new List<int>();
            ids.Add(id);
        }

        if (_entryPointId < 0)
        {
            // First node
            _entryPointId = id;
            _maxLevel = level;
            return id;
        }

        var ep = _entryPointId;

        // Phase 1: Greedily descend from top to node's level + 1
        for (var lc = _maxLevel; lc > level; lc--)
        {
            var nearest = GreedyClosest(vector, ep, lc);
            ep = nearest;
        }

        // Phase 2: Insert at each layer from min(level, _maxLevel) down to 0
        for (var lc = Math.Min(level, _maxLevel); lc >= 0; lc--)
        {
            var candidates = SearchLayer(vector, ep, _efConstruction, lc);
            var capacity = lc == 0 ? _Mmax0 : _M;
            var neighbors = SelectLinks(candidates, capacity, keepPruned: true);
            node.SetNeighbors(lc, neighbors);
            foreach (var neighbor in neighbors)
            {
                // All supported metrics are symmetric. Reuse the distance already measured
                // by the construction search when pruning the reciprocal list.
                var links = _nodes[neighbor.NodeId].GetNeighbors(lc);
                var link = new SearchCandidate(id, neighbor.Distance);
                int position = ~links.BinarySearch(link, SearchCandidate.ByDistance);
                links.Insert(position, link);
                // A bottom-layer list may run past capacity before it is pruned back, so the
                // heuristic runs once per several insertions rather than on every one.
                if (links.Count <= (lc == 0 ? _layerZeroShrinkThreshold : capacity)) continue;
                _nodes[neighbor.NodeId].SetNeighbors(lc, SelectLinks(links, capacity, keepPruned: true));
            }
            ep = neighbors[0].NodeId;
        }

        // Update entry point if new node has higher level
        if (level > _maxLevel)
        {
            _entryPointId = id;
            _maxLevel = level;
        }

        return id;
    }

    /// <summary>
    /// Soft-deletes every node currently associated with <paramref name="externalId"/> (tombstone).
    /// Tombstoned nodes are excluded from search results but remain in the graph for routing until the
    /// next full rebuild compacts them. Returns the number of nodes newly tombstoned.
    /// </summary>
    public int Remove(object externalId)
    {
        if (externalId == null || !_externalToNodeIds.Remove(externalId, out var nodeIds))
            return 0;

        var removed = 0;
        foreach (var nodeId in nodeIds)
            if (_deleted.Add(nodeId))
                removed++;
        return removed;
    }

    /// <summary>
    /// Search for the k nearest neighbors to the query vector.
    /// </summary>
    /// <param name="query">Query vector.</param>
    /// <param name="k">Number of results.</param>
    /// <param name="efSearch">Search beam width (higher = more accurate, slower). Defaults to efConstruction.</param>
    public List<SearchResult> Search(float[] query, int k, int efSearch = 0)
    {
        if (_entryPointId < 0 || _nodes.Count == 0)
            return new List<SearchResult>();

        efSearch = Math.Max(k, efSearch <= 0 ? _efConstruction : efSearch);

        var ep = _entryPointId;

        // Greedily descend from top layer
        for (var lc = _maxLevel; lc > 0; lc--)
        {
            ep = GreedyClosest(query, ep, lc);
        }

        // Search at layer 0 with beam width efSearch
        var candidates = SearchLayer(query, ep, efSearch, 0);

        return candidates
            .Where(c => _deleted.Count == 0 || !_deleted.Contains(c.NodeId))
            .OrderBy(c => c.Distance)
            .Take(k)
            .Select(c => new SearchResult(c.NodeId, c.Distance, _nodes[c.NodeId].ExternalId, _nodes[c.NodeId].Vector))
            .ToList();
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    // Validate derived postings when pairing a persisted graph with authoritative MVCC rows.
    internal bool TryShareRestoredVectors(List<IndexedVector> rows)
    {
        if (rows.Count != _nodes.Count - _deleted.Count) return false;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!_externalToNodeIds.TryGetValue(row.Id, out var ids)) return false;
            float[]? match = null;
            foreach (int id in ids)
            {
                if (_deleted.Contains(id)) continue;
                var vector = _nodes[id].Vector;
                if (!vector.AsSpan().SequenceEqual(row.Values)) continue;
                match = vector;
                break;
            }
            if (match == null) return false;
            rows[i] = row with { Values = match };
        }
        return true;
    }

    /// <summary>
    /// Serializes the full graph (nodes, vectors, per-layer adjacency, external ids, tombstones, entry
    /// point) so it can be restored on open without an O(n log n) rebuild. Construction parameters
    /// (M, efConstruction) are not written — they come from the index definition on read.
    /// </summary>
    internal void WriteTo(BinaryWriter writer)
    {
        writer.Write(_entryPointId);
        writer.Write(_maxLevel);
        writer.Write(_nextNodeId);

        writer.Write(_nodes.Count);
        foreach (var node in _nodes)
        {
            writer.Write(node.Id);
            writer.Write(node.Level);

            writer.Write(node.Vector.Length);
            foreach (var component in node.Vector)
                writer.Write(component);

            GraphDataSerializer.WriteValue(writer, node.ExternalId);

            for (var layer = 0; layer <= node.Level; layer++)
            {
                var neighbors = node.GetNeighbors(layer);
                writer.Write(neighbors.Count);
                foreach (var neighbor in neighbors)
                    { writer.Write(neighbor.NodeId); writer.Write(neighbor.Distance); }
            }
        }

        writer.Write(_deleted.Count);
        foreach (var deleted in _deleted)
            writer.Write(deleted);
    }

    /// <summary>Restores a graph written by <see cref="WriteTo"/>, rebinding the metric distance function.</summary>
    internal static HnswGraph ReadFrom(
        BinaryReader reader,
        int m,
        int efConstruction,
        Func<float[], float[], double> distanceFunc, bool cosine = false)
    {
        var graph = new HnswGraph(m, efConstruction, distanceFunc, cosine);
        graph._entryPointId = reader.ReadInt32();
        graph._maxLevel = reader.ReadInt32();
        graph._nextNodeId = reader.ReadInt32();

        var nodeCount = reader.ReadInt32();
        if (nodeCount != graph._nextNodeId || nodeCount < 0)
            throw new InvalidDataException("Unexpected HNSW node count.");
        graph._nodes.AddRange(Enumerable.Repeat<HnswNode>(null!, nodeCount));
        for (var i = 0; i < nodeCount; i++)
        {
            var id = reader.ReadInt32();
            var level = reader.ReadInt32();

            var vectorLength = reader.ReadInt32();
            var vector = new float[vectorLength];
            for (var k = 0; k < vectorLength; k++)
                vector[k] = reader.ReadSingle();

            var externalId = GraphDataSerializer.ReadValue(reader);
            var node = new HnswNode(id, vector, level, externalId, cosine);

            for (var layer = 0; layer <= level; layer++)
            {
                var neighborCount = reader.ReadInt32();
                var neighbors = new List<SearchCandidate>(neighborCount);
                for (var k = 0; k < neighborCount; k++)
                    neighbors.Add(new(reader.ReadInt32(), reader.ReadDouble()));
                node.SetNeighbors(layer, neighbors);
            }

            if ((uint)id >= (uint)nodeCount || graph._nodes[id] != null)
                throw new InvalidDataException("Invalid HNSW node ID.");
            graph._nodes[id] = node;
            if (externalId != null)
            {
                if (!graph._externalToNodeIds.TryGetValue(externalId, out var ids))
                    graph._externalToNodeIds[externalId] = ids = new List<int>();
                ids.Add(id);
            }
        }

        var deletedCount = reader.ReadInt32();
        for (var i = 0; i < deletedCount; i++)
            graph._deleted.Add(reader.ReadInt32());

        return graph;
    }

    // ── Core HNSW Algorithms ─────────────────────────────────────────────────

    /// <summary>
    /// Greedy search within a single layer to find the closest node to the query.
    /// </summary>
    private int GreedyClosest(float[] query, int entryNodeId, int layer)
    {
        var currentId = entryNodeId;
        var norm = QueryNorm(query);
        var currentDist = Distance(query, norm, _nodes[currentId]);

        while (true)
        {
            var improved = false;
            foreach (var link in _nodes[currentId].GetNeighbors(layer))
            {
                var neighborId = link.NodeId;
                var dist = Distance(query, norm, _nodes[neighborId]);
                if (dist < currentDist)
                {
                    currentDist = dist;
                    currentId = neighborId;
                    improved = true;
                }
            }
            if (!improved) break;
        }

        return currentId;
    }

    /// <summary>
    /// Beam search within a layer. Returns the ef closest candidates found.
    /// </summary>
    internal List<SearchCandidate> SearchLayer(float[] query, int entryNodeId, int ef, int layer)
    {
        var workspace = Interlocked.Exchange(ref _workspace, null) ?? new SearchWorkspace();
        try { return SearchLayer(query, entryNodeId, ef, layer, workspace); }
        finally { Interlocked.CompareExchange(ref _workspace, workspace, null); }
    }

    private sealed class SearchWorkspace
    {
        internal readonly PriorityQueue<int, SearchCandidate> Frontier = new(SearchCandidate.ByDistance);
        internal readonly PriorityQueue<int, SearchCandidate> Retained = new(SearchCandidate.ByDistanceDescending);
        private int[] _visited = [];
        private int _generation;

        internal (int[] Marks, int Generation) Start(int count)
        {
            Frontier.Clear();
            Retained.Clear();
            if (_visited.Length < count)
                _visited = new int[Math.Max(count, Math.Max(16, _visited.Length * 2))];
            if (_generation == int.MaxValue)
            {
                Array.Clear(_visited);
                _generation = 0;
            }
            return (_visited, ++_generation);
        }
    }

    private List<SearchCandidate> SearchLayer(float[] query, int entryNodeId, int ef, int layer, SearchWorkspace workspace)
    {
        var (visited, generation) = workspace.Start(_nodes.Count);
        visited[entryNodeId] = generation;
        float norm = QueryNorm(query);
        var entry = new SearchCandidate(entryNodeId, Distance(query, norm, _nodes[entryNodeId]));
        var frontier = workspace.Frontier;
        var retained = workspace.Retained;
        frontier.Enqueue(entryNodeId, entry);
        retained.Enqueue(entryNodeId, entry);

        while (frontier.TryDequeue(out var id, out var closest))
        {
            retained.TryPeek(out _, out var worst);
            if (retained.Count == ef && closest.Distance > worst.Distance) break;
            foreach (var link in _nodes[id].GetNeighbors(layer))
            {
                int neighbor = link.NodeId;
                if (visited[neighbor] == generation) continue;
                visited[neighbor] = generation;
                var candidate = new SearchCandidate(neighbor, Distance(query, norm, _nodes[neighbor]));
                retained.TryPeek(out _, out worst);
                if (retained.Count == ef && SearchCandidate.ByDistance.Compare(candidate, worst) >= 0) continue;
                frontier.Enqueue(neighbor, candidate);
                if (retained.Count == ef) retained.Dequeue();
                retained.Enqueue(neighbor, candidate);
            }
        }
        return retained.UnorderedItems.Select(item => item.Priority).ToList();
    }

    // Keep a farther link when a nearer selected
    // neighbor cannot reach its candidate more cheaply (SELECT-NEIGHBORS-HEURISTIC).
    private List<SearchCandidate> SelectLinks(List<SearchCandidate> candidates, int capacity, bool keepPruned)
    {
        candidates.Sort(SearchCandidate.ByDistance);
        if (keepPruned && candidates.Count <= capacity) return candidates;
        var selected = new List<SearchCandidate>(capacity);
        var skipped = keepPruned ? new List<SearchCandidate>() : null;
        foreach (var candidate in candidates)
        {
            var node = _nodes[candidate.NodeId];
            bool covered = false;
            foreach (var link in selected)
            {
                if (Distance(node.Vector, node.Norm, _nodes[link.NodeId]) < candidate.Distance)
                {
                    covered = true;
                    break;
                }
            }
            if (covered)
                skipped?.Add(candidate);
            else selected.Add(candidate);
            if (selected.Count == capacity) break;
        }
        if (skipped != null) selected.AddRange(skipped.Take(capacity - selected.Count));
        selected.Sort(SearchCandidate.ByDistance);
        return selected;
    }

    private float QueryNorm(float[] query) => _cosine ? MathF.Sqrt(SimilaritySearch.Dot(query, query)) : 0;

    private double Distance(float[] query, float norm, HnswNode node)
    {
        if (!_cosine) return _distanceFunc(query, node.Vector);
        if (query.Length != node.Vector.Length) throw new ArgumentException("Vectors must have the same length.");
        return norm == 0 || node.Norm == 0 ? 1d : 1d - SimilaritySearch.Dot(query, node.Vector) / (norm * node.Norm);
    }

    private int RandomLevel()
    {
        var r = _rng.NextDouble();
        return (int)Math.Floor(-Math.Log(r) * _mL);
    }

    // ── Inner Types ──────────────────────────────────────────────────────────

    internal sealed class HnswNode
    {
        public int Id { get; }
        public float[] Vector { get; }
        public int Level { get; }
        public object? ExternalId { get; }

        // Adjacency lists per layer
        public float Norm { get; }
        private readonly List<SearchCandidate>[] _neighbors;

        public HnswNode(int id, float[] vector, int level, object? externalId, bool cosine)
        {
            Id = id;
            Vector = vector;
            Norm = cosine ? MathF.Sqrt(SimilaritySearch.Dot(vector, vector)) : 0;
            Level = level;
            ExternalId = externalId;
            _neighbors = new List<SearchCandidate>[level + 1];
            for (var i = 0; i <= level; i++)
                _neighbors[i] = new();
        }

        public List<SearchCandidate> GetNeighbors(int layer)
            => _neighbors[layer];

        public void SetNeighbors(int layer, List<SearchCandidate> neighbors)
        {
            if (layer < _neighbors.Length)
                _neighbors[layer] = neighbors;
        }
    }

    internal readonly record struct SearchCandidate(int NodeId, double Distance)
    {
        public static readonly IComparer<SearchCandidate> ByDistance =
            Comparer<SearchCandidate>.Create((a, b) =>
            {
                var cmp = a.Distance.CompareTo(b.Distance);
                return cmp != 0 ? cmp : a.NodeId.CompareTo(b.NodeId);
            });

        public static readonly IComparer<SearchCandidate> ByDistanceDescending =
            Comparer<SearchCandidate>.Create((a, b) =>
            {
                var cmp = b.Distance.CompareTo(a.Distance);
                return cmp != 0 ? cmp : b.NodeId.CompareTo(a.NodeId);
            });
    }

    internal sealed record SearchResult(int NodeId, double Distance, object? ExternalId, float[] Vector);
}
