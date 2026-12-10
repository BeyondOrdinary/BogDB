using System.Collections.Immutable;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Extension;

public class HnswAccuracyTests
{
    [Theory]
    [InlineData(384)]
    [InlineData(1536)]
    public void LayerZeroRoutesBetweenClustersAcrossConstructionSeeds(int dimensions)
    {
        var random = new Random(991);
        float[] Noise() => Enumerable.Range(0, dimensions).Select(_ => 2 * random.NextSingle() - 1).ToArray();
        var centers = Enumerable.Range(0, 1000).Select(_ => Noise()).ToArray();
        float[] Sample()
        {
            var center = centers[random.Next(centers.Length)];
            return Noise().Select((v, i) => center[i] + 0.85f * v).ToArray();
        }

        var rows = Enumerable.Range(0, 6000).Select(_ => Sample()).ToArray();
        var typical = Enumerable.Range(0, 32).Select(_ => Sample()).ToArray();
        // Queries between clusters exercise routing even when a narrow beam already
        // retrieves every true neighbor for a query near a cluster center.
        var boundaries = Enumerable.Range(0, 32).Select(_ =>
        {
            var a = Sample();
            var b = Sample();
            var noise = Noise();
            return a.Select((v, i) => (v + b[i]) / 2 + 12 * noise[i]).ToArray();
        }).ToArray();
        var queries = typical.Concat(boundaries).ToArray();
        var truth = queries.Select(q => rows.Select((v, i) => (i, score: SimilaritySearch.CosineSimilarity(q, v)))
            .OrderByDescending(x => x.score).Take(10).Select(x => x.i).ToHashSet()).ToArray();
        foreach (int seed in new[] { 17, 83, 822 })
        {
            var graph = new HnswGraph(30, 200, cosine: true, seed: seed);
            for (int i = 0; i < rows.Length; i++) graph.Insert(rows[i], i);
            int Hits(int i, int beam) => graph.Search(queries[i], 10, beam).Count(r => truth[i].Contains(r.NodeId));
            int normal = Enumerable.Range(0, typical.Length).Sum(i => Hits(i, 200));
            Assert.True(normal >= typical.Length * 10 * 0.90, $"Seed {seed}: {normal} typical hits");
            int narrow = Enumerable.Range(typical.Length, boundaries.Length).Sum(i => Hits(i, 200));
            int wide = Enumerable.Range(typical.Length, boundaries.Length).Sum(i => Hits(i, 800));
            // A graph that traps the search scores the same below 100% at both beams. A narrow beam
            // that already finds every neighbor leaves nothing to gain, but the wide beam must match it.
            int all = boundaries.Length * 10;
            Assert.True(wide > narrow || (narrow == all && wide == all), $"Seed {seed}: {narrow} of {all} hits at 200, {wide} at 800");
        }
    }

    [Fact]
    public void UniformDataKeepsADenseBottomLayer()
    {
        // Without structure to route through, recall depends on bottom-layer degree. Thirty
        // links per node scored 84-86% at this beam; 2M links with diverse selection score 94%.
        const int dimensions = 128;
        static float[] Uniform(Random random) =>
            Enumerable.Range(0, dimensions).Select(_ => (float)(2 * random.NextDouble() - 1)).ToArray();
        var dataRandom = new Random(7);
        var queryRandom = new Random(99);
        var rows = Enumerable.Range(0, 5000).Select(_ => Uniform(dataRandom)).ToArray();
        var queries = Enumerable.Range(0, 64).Select(_ => Uniform(queryRandom)).ToArray();
        var expected = queries.Select(q => rows.Select((v, i) => (i, score: SimilaritySearch.CosineSimilarity(q, v)))
            .OrderByDescending(x => x.score).Take(10).Select(x => x.i).ToHashSet()).ToArray();
        foreach (int seed in new[] { 17, 83, 822 })
        {
            var graph = new HnswGraph(30, 200, cosine: true, seed: seed);
            for (int i = 0; i < rows.Length; i++) graph.Insert(rows[i], i);
            int hits = queries.Select((q, i) => graph.Search(q, 10, 50).Count(r => expected[i].Contains(r.NodeId))).Sum();
            Assert.True(hits >= queries.Length * 10 * 0.90, $"Seed {seed}: {hits} hits at beam 50");
        }
    }

    [Fact]
    public void DefaultBeamRetainsRoutesBetweenTightClusters()
    {
        const int dimensions = 384;
        static float[] Uniform(Random random) =>
            Enumerable.Range(0, dimensions).Select(_ => (float)(2 * random.NextDouble() - 1)).ToArray();
        var centerRandom = new Random(1234);
        var centers = Enumerable.Range(0, 200).Select(_ => Uniform(centerRandom)).ToArray();
        float[] Sample(Random random)
        {
            var center = centers[random.Next(centers.Length)];
            return Uniform(random).Select((v, i) => center[i] + 0.15f * v).ToArray();
        }
        var dataRandom = new Random(7);
        var queryRandom = new Random(99);
        var rows = Enumerable.Range(0, 20000).Select(_ => Sample(dataRandom)).ToArray();
        var queries = Enumerable.Range(0, 64).Select(_ => Sample(queryRandom)).ToArray();
        var expected = queries.Select(q => rows.Select((v, i) => (i, score: SimilaritySearch.CosineSimilarity(q, v)))
            .OrderByDescending(x => x.score).Take(10).Select(x => x.i).ToHashSet()).ToArray();
        foreach (int seed in new[] { 17, 83, 822 })
        {
            var graph = new HnswGraph(30, 200, cosine: true, seed: seed);
            for (int i = 0; i < rows.Length; i++) graph.Insert(rows[i], i);
            int hits = queries.Select((q, i) => graph.Search(q, 10, 200).Count(r => expected[i].Contains(r.NodeId))).Sum();
            Assert.True(hits >= queries.Length * 10 * 0.95, $"Seed {seed}: {hits} default-beam hits");
        }
    }

    [Fact]
    public void LayerKeepsClosestCandidatesWhenTheBeamIsFull()
    {
        var graph = new HnswGraph(m: 4, seed: 17);
        for (int i = 0; i < 8; i++) graph.Insert([(float)i], i);
        Assert.Equal(new[] { 7, 6, 5 }, graph.SearchLayer([7f], 0, 3, 0)
            .OrderBy(c => c.Distance).Select(c => c.NodeId));
    }

    [Fact]
    public async Task CompactionReplaysChangesMadeDuringTheBuildBeforeSwapping()
    {
        var original = new HnswGraph(seed: 7);
        var rows = ImmutableDictionary<object, IndexedVector>.Empty;
        for (int i = 0; i < 512; i++)
        {
            var row = new IndexedVector(i, i, [(float)i]);
            rows = rows.Add(i, row);
            original.Insert(row.Values, row.Id);
        }

        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var graph = new CompactableHnswGraph(original, () =>
        {
            started.Set();
            resume.Wait();
            return new HnswGraph(seed: 13);
        });
        var gate = new object();
        void Write(int key, float? value)
        {
            lock (gate)
            {
                var previous = rows.GetValueOrDefault(key);
                var next = value.HasValue ? new IndexedVector(key, key, [value.Value]) : null;
                rows = next == null ? rows.Remove(key) : rows.SetItem(key, next);
                graph.Apply(previous?.Id, next, rows, gate);
            }
        }

        for (int i = 0; i < 256; i++) Write(i, -i);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            Write(0, null);
            Write(1, 15);
            Write(1, 21);
            Write(700, 700);
            Assert.Same(original, graph.Current);
            Assert.True(original.TryShareRestoredVectors(rows.Values.ToList()));
        }
        finally { resume.Set(); }
        await graph.Compaction!;
        Assert.NotSame(original, graph.Current);
        Assert.Equal(515, graph.Current.Count);
        Assert.Equal(rows.Count, graph.Current.LiveCount);
        Assert.True(graph.Current.TryShareRestoredVectors(rows.Values.ToList()));
    }

    [Theory]
    [InlineData("l2")]
    [InlineData("dotproduct")]
    public void ConstructionDistanceIncludesTheSimdTail(string metric)
    {
        var distance = HnswIndexBuilder.ResolveDistance(metric);
        var left = Enumerable.Range(0, 37).Select(i => (float)(i % 5 - 2)).ToArray();
        var right = Enumerable.Range(0, 37).Select(i => (float)(i % 7 - 3)).ToArray();
        double expected = left.Zip(right, (a, b) => metric == "l2" ? (a - b) * (a - b) : -a * b).Sum();
        Assert.Equal(expected, distance(left, right));
        Assert.Throws<ArgumentException>(() => distance(left, right[..^1]));
    }

    [Fact]
    public void OverlappingSearchesUseIndependentCandidateAndVisitedState()
    {
        var graph = new HnswGraph(m: 8, seed: 83);
        for (int i = 0; i < 512; i++) graph.Insert([(float)i], i);
        Parallel.For(0, 512, i =>
        {
            var nearest = graph.Search([(float)i], 1, 32);
            Assert.Equal(i, Assert.Single(nearest).ExternalId);
        });
    }

    [Theory]
    [InlineData(128, "cosine", false)]
    [InlineData(384, "cosine", false)]
    [InlineData(128, "dotproduct", false)]
    [InlineData(384, "dotproduct", false)]
    [InlineData(128, "l2", false)]
    [InlineData(384, "l2", false)]
    [InlineData(384, "cosine", true)]
    public void HighDimensionalRecallAgainstExhaustiveSearch(int dimensions, string metric, bool clustered)
    {
        var rng = new Random(947);
        float[] Sample() => Enumerable.Range(0, dimensions).Select(_ => 2 * rng.NextSingle() - 1).ToArray();
        var centers = Enumerable.Range(0, 8).Select(_ => Sample()).ToArray();
        float[] Point(int i)
        {
            var p = Sample();
            if (clustered)
                for (int j = 0; j < p.Length; j++) p[j] += centers[i % centers.Length][j];
            return p;
        }
        var distance = HnswIndexBuilder.ResolveDistance(metric);
        var graph = new HnswGraph(30, 100, distance, cosine: metric == "cosine", seed: 822);
        var rows = Enumerable.Range(0, 10000).Select(Point).ToArray();
        foreach (var row in rows) graph.Insert(row);
        int hits = 0;
        for (int i = 0; i < 20; i++)
        {
            var query = Point(i);
            var nearest = rows.Select((v,id) => (id, score: distance(query,v)))
                .OrderBy(p => p.score).Take(10).Select(p => p.id).ToHashSet();
            hits += graph.Search(query, 10, 400).Count(p => nearest.Contains(p.NodeId));
        }
        Assert.True(hits >= 180, $"{metric}, {dimensions} dimensions, clustered={clustered}: {hits}/200");
    }

    [Fact]
    public async Task RebuildMergesConcurrentChangesAndKeepsOlderViews()
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        using var middle = new BogConnection(db);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gate = new object();
        var original = new IndexedVector(0, 0, [0f]);
        var index = new VectorSnapshotIndex([original], 0, rows =>
        {
            started.Set();
            release.Wait();
            return new VectorTree(rows);
        });
        void Write(params (int key, float? value)[] changes)
        {
            writer.BeginWriteTransaction();
            var tx = writer.ClientContext.ActiveTransaction!;
            tx.TrackVersionedAction(UndoRecordType.UPDATE_INFO, () =>
            {
                lock (gate)
                    foreach (var (key,value) in changes)
                        index.Change(db, tx, key, value.HasValue ? new(key,key,[value.Value]) : null, gate);
            }, () => {});
            writer.Commit();
        }
        object? Find(ulong timestamp)
        {
            lock (gate) return index.Search(timestamp, "l2", [0f], 1).Single().ExternalId;
        }
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        Write(Enumerable.Range(0, 256).Select(i => (i, (float?)(i + 1))).ToArray());
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            middle.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
            Write((0,null), (400,0f));
            Assert.Equal(400, Find(ulong.MaxValue));
            Assert.Equal(0, Find(reader.ClientContext.ActiveTransaction!.StartTS));
        }
        finally { release.Set(); }
        await index.RebuildTask!;
        Assert.Equal(400, Find(ulong.MaxValue));
        Assert.Equal(0, Find(middle.ClientContext.ActiveTransaction!.StartTS));
        Assert.Equal(0, Find(reader.ClientContext.ActiveTransaction!.StartTS));
    }
}
