using System.Collections.Immutable;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Extension;

public class HnswAccuracyTests
{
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
