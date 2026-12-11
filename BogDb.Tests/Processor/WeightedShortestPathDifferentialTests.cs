using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Compares WSHORTEST and ALL WSHORTEST with a brute-force enumeration of simple paths on random
/// graphs: parallel edges, zero weights, both arrow directions, lower and upper hop bounds, DOUBLE
/// weights, a per-hop filter that selects the prefix search, and LIMIT.
/// </summary>
public class WeightedShortestPathDifferentialTests
{
    private sealed record Edge(int From, int To, double W, long Eid);

    private static IEnumerable<(int Dst, double Cost, long[] Eids)> SimplePaths(int n, List<Edge> edges, int s, int lo, int hi, bool both)
    {
        var stack = new Stack<(int Node, double Cost, List<long> Eids, HashSet<int> Seen)>();
        stack.Push((s, 0, new List<long>(), new HashSet<int> { s }));
        while (stack.Count > 0)
        {
            var (node, cost, eids, seen) = stack.Pop();
            if (eids.Count >= lo && eids.Count <= hi && node != s) yield return (node, cost, eids.ToArray());
            if (eids.Count == hi) continue;
            foreach (var e in edges)
            {
                var steps = new List<int>();
                if (e.From == node) steps.Add(e.To);
                if (both && e.To == node && e.From != e.To) steps.Add(e.From);
                foreach (var next in steps)
                {
                    if (seen.Contains(next)) continue;
                    stack.Push((next, cost + e.W, new List<long>(eids) { e.Eid }, new HashSet<int>(seen) { next }));
                }
            }
        }
    }

    [Theory]
    [InlineData("int", "", "")]
    [InlineData("double", "", "")]
    [InlineData("int", " (e, x | WHERE abs(e.w) < 100)", "")]
    [InlineData("int", "", " LIMIT 1")]
    public void MatchesBruteForceEnumeration(string weightType, string hopFilter, string limit)
    {
        var log = new List<string>();
        var rnd = new Random(12345);
        int checks = 0, mismatches = 0;
        for (int g = 0; g < 40; g++)
        {
            int n = rnd.Next(3, 8);
            var edges = new List<Edge>();
            int m = rnd.Next(n, n * 3);
            for (int i = 0; i < m; i++)
            {
                int a = rnd.Next(1, n + 1), b = rnd.Next(1, n + 1);
                if (a == b) continue;
                edges.Add(new Edge(a, b, weightType == "double" ? new[] { 0.0, 0.5, 1.25, 2.0 }[rnd.Next(0, 4)] : rnd.Next(0, 4), i + 1));
            }
            using var db = BogDatabase.CreateInMemory();
            using var c = new BogConnection(db);
            c.Query("CREATE NODE TABLE N(id INT64 PRIMARY KEY)").ThrowIfFailed();
            c.Query($"CREATE REL TABLE R(FROM N TO N, w {(weightType == "double" ? "DOUBLE" : "INT64")}, eid INT64)").ThrowIfFailed();
            c.Query($"UNWIND range(1, {n}) AS i CREATE (:N {{id: i}})").ThrowIfFailed();
            foreach (var e in edges)
                c.Query($"MATCH (a:N {{id:{e.From}}}), (b:N {{id:{e.To}}}) CREATE (a)-[:R {{w:{e.W.ToString(System.Globalization.CultureInfo.InvariantCulture)}, eid:{e.Eid}}}]->(b)").ThrowIfFailed();

            foreach (var both in new[] { false, true })
            foreach (var (lo, hi) in new[] { (1, 1), (1, 2), (1, 3), (2, 3), (2, 4), (3, 4), (1, int.MaxValue) })
            foreach (var all in new[] { false, true })
            {
                int s = rnd.Next(1, n + 1);
                var range = hi == int.MaxValue ? "" : $" {lo}..{hi}";
                var arrow = both ? "-" : "->";
                var q = $"MATCH p=(a:N {{id:{s}}})-[:R* {(all ? "ALL " : "")}WSHORTEST(w){range}{hopFilter}]{arrow}(b:N) RETURN b.id, cost(p), properties(rels(p), 'eid'){limit}";
                var r = c.Query(q);
                checks++;
                if (!r.IsSuccess) { mismatches++; log.Add($"ERR g{g} {q}: {r.ErrorMessage}"); continue; }
                var got = new List<(int, double, long[])>();
                while (r.HasNext())
                {
                    var row = r.GetNext();
                    got.Add(((int)Convert.ToInt64(row.GetValue(0)), Convert.ToDouble(row.GetValue(1)),
                        ((System.Collections.IEnumerable)row.GetValue(2)!).Cast<object>().Select(Convert.ToInt64).ToArray()));
                }
                var expected = SimplePaths(n, edges, s, lo, Math.Min(hi, n), both).ToList();
                var best = expected.GroupBy(p => p.Dst).ToDictionary(gr => gr.Key, gr => gr.Min(p => p.Cost));
                var optimal = expected.Where(p => p.Cost == best[p.Dst]).Select(p => (p.Dst, p.Cost, string.Join(",", p.Eids))).ToHashSet();
                var gotSet = got.Select(p => (p.Item1, p.Item2, string.Join(",", p.Item3))).ToList();
                string? problem = null;
                if (limit.Length > 0)
                {
                    if (best.Count > 0 && (gotSet.Count != 1 || !optimal.Contains(gotSet[0]))) problem = $"LIMIT 1 row not optimal: [{string.Join(" ", gotSet)}]";
                    else if (best.Count == 0 && gotSet.Count != 0) problem = "LIMIT 1 returned a row for no paths";
                }
                else if (all)
                {
                    if (gotSet.Count != gotSet.Distinct().Count()) problem = "duplicate rows";
                    else if (!gotSet.ToHashSet().SetEquals(optimal)) problem = $"want {optimal.Count} got {gotSet.Count}: missing [{string.Join(" ", optimal.Except(gotSet).Take(3))}] extra [{string.Join(" ", gotSet.Except(optimal).Take(3))}]";
                }
                else
                {
                    var dsts = got.Select(p => p.Item1).ToList();
                    if (dsts.Count != dsts.Distinct().Count()) problem = "more than one path per destination";
                    else if (!dsts.ToHashSet().SetEquals(best.Keys)) problem = $"destinations want [{string.Join(",", best.Keys.Order())}] got [{string.Join(",", dsts.Order())}]";
                    else if (gotSet.Any(p => !optimal.Contains(p))) problem = $"non-optimal or invalid path [{string.Join(" ", gotSet.Where(p => !optimal.Contains(p)).Take(3))}]";
                }
                if (problem != null)
                {
                    mismatches++;
                    log.Add($"g{g} n={n} edges=[{string.Join(" ", edges.Select(e => $"{e.Eid}:{e.From}>{e.To}w{e.W}"))}] {q}\n    {problem}");
                }
            }
        }
        Assert.True(mismatches == 0, $"{mismatches} of {checks} queries differ:\n{string.Join("\n", log.Take(5))}");
    }
}
