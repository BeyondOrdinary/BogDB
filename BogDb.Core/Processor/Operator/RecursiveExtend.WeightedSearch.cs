using BogDb.Core.Binder;

namespace BogDb.Core.Processor.Operator;

public sealed partial class RecursiveExtend
{
    private sealed class WeightedNode(string table, object id)
    {
        public string Table { get; } = table;
        public object Id { get; } = id;
        public List<WeightedArc> Outgoing { get; } = [];
        public List<WeightedArc> Incoming { get; } = [];
    }

    private sealed record WeightedArc(WeightedNode From, WeightedNode To, PathStep Step, PathCost Weight);

    private IEnumerable<FoundPath> WeightedShortestPaths(object startId, string startTableName,
        ExecutionContext context, bool all)
    {
        // A function or subquery in a hop filter may have side effects or vary between visits.
        if (!StableHopExpression(_queryRel.PerHopPredicate) || !StableHopExpression(_queryRel.InlinePropertyBag) ||
            _queryRel.InlineProperties.Any(p => !StableHopExpression(p.Value)))
        {
            foreach (var path in WeightedPathsByPrefix(startId, startTableName, context, all))
                yield return path;
            yield break;
        }

        var start = new WeightedNode(startTableName, startId);
        var graph = LoadWeightedEdges(start, context);
        var upper = Math.Min(_upperBound, graph.Count - 1); // a simple path visits each node at most once
        if (_lowerBound > upper) yield break;
        // When a route mixes DOUBLE and integers beyond exact DOUBLE precision, even equal
        // numeric prefixes can diverge on the next addition. Preserve their individual sums.
        if (graph.HasFloating && graph.MaxInteger * (uint)upper > ((UInt128)1 << 53))
        {
            foreach (var path in MixedPrecisionPaths(start, _lowerBound, upper, all))
                yield return path;
            yield break;
        }

        // Fix the first minimum-1 edges when there is a minimum above one. Their vertices
        // cannot occur in the suffix. A cheaper but too-short path must not suppress a legal one.
        var prefixLength = Math.Max(0, _lowerBound - 1);
        var eligible = new Dictionary<WeightedNode, bool>();
        bool CanReturn(WeightedNode node)
        {
            if (eligible.TryGetValue(node, out var cached)) return cached;
            var destination = _queryRel.DstNode;
            var matches = destination.TableNames.Count == 0 || destination.TableNames.Contains(node.Table, StringComparer.OrdinalIgnoreCase);
            // Reject a constant destination filter before tracing its paths. With a writer the
            // destination properties can change between emitted rows, so leave that check downstream.
            if (matches && context.Transaction.IsReadOnly() && destination.InlineProperties.Count > 0 &&
                destination.InlineProperties.All(p => p.Value is LiteralExpression or BoundParameterExpression))
            {
                matches = TryResolveNode(node.Id, [node.Table], context.Transaction, out _, out var properties) &&
                    InlinePropertyMatcher.Matches(destination.InlineProperties, null, properties, context, node.Id);
            }
            return eligible[node] = matches && !IsFilteredBySemiMask(context, node.Table, node.Id);
        }

        var minimum = new Dictionary<WeightedNode, PathCost>();
        if (prefixLength > 0)
        {
            foreach (var prefix in Prefixes(start, prefixLength, prefixLength))
            {
                var distances = Distances(prefix, upper - prefixLength);
                foreach (var (node, labels) in distances)
                {
                    if (node == prefix.End) continue;
                    var cost = labels[^1].Cost;
                    if (!minimum.TryGetValue(node, out var best) || cost.CompareTo(best) < 0)
                        minimum[node] = cost;
                }
            }
        }

        var emitted = new HashSet<WeightedNode>();
        foreach (var prefix in Prefixes(start, prefixLength, prefixLength))
        {
            var budget = upper - prefixLength;
            var distances = Distances(prefix, budget);
            foreach (var (target, labels) in distances)
            {
                if ((_lowerBound > 0 && target == prefix.End) || !CanReturn(target)) continue;
                var best = labels[^1];
                if (prefixLength > 0 && best.Cost.CompareTo(minimum[target]) != 0) continue;
                if (!all && !emitted.Add(target)) continue;
                // For one answer the first depth attaining the minimum is sufficient.
                foreach (var path in TracePaths(target, prefix, distances, all ? budget : best.Depth, all && graph.HasFloating))
                {
                    yield return path;
                    if (!all) break;
                }
            }
        }
    }

    private static bool StableHopExpression(Expression? expression) => expression switch
    {
        null or LiteralExpression or VariableExpression or PropertyExpression or BoundParameterExpression => true,
        BoundComparisonExpression comparison => StableHopExpression(comparison.Left) && StableHopExpression(comparison.Right),
        BoundBooleanExpression boolean => StableHopExpression(boolean.Left) && StableHopExpression(boolean.Right),
        _ => false
    };

    // Read and validate every traversable edge once per input binding, including back edges.
    private (int Count, bool HasFloating, UInt128 MaxInteger) LoadWeightedEdges(WeightedNode start, ExecutionContext context)
    {
        bool hasFloating = false;
        UInt128 maxInteger = 0;
        var nodes = new Dictionary<(string, object), WeightedNode> { [(start.Table, start.Id)] = start };
        var queue = new Queue<(WeightedNode Node, int Depth)>();
        queue.Enqueue((start, 0));
        while (queue.TryDequeue(out var current))
        {
            if (current.Depth == _upperBound) continue;
            foreach (var step in NextSteps(current.Node.Id, current.Node.Table, context))
            {
                var key = (step.NodeTableName, step.NodeId);
                if (!nodes.TryGetValue(key, out var to))
                {
                    nodes[key] = to = new WeightedNode(key.NodeTableName, key.NodeId);
                    queue.Enqueue((to, current.Depth + 1));
                }
                var weight = ReadWeight(step);
                hasFloating |= weight.Floating.HasValue;
                maxInteger = UInt128.Max(maxInteger, weight.Integer);
                var arc = new WeightedArc(current.Node, to, step, weight);
                current.Node.Outgoing.Add(arc);
                to.Incoming.Add(arc);
            }
        }
        return (nodes.Count, hasFloating, maxInteger);
    }

    private sealed record Prefix(WeightedNode End, List<WeightedArc> Edges, HashSet<WeightedNode> Blocked, PathCost Cost);

    private static IEnumerable<Prefix> Prefixes(WeightedNode start, int minimum, int maximum)
    {
        var pending = new Stack<Prefix>();
        pending.Push(new Prefix(start, [], [], default));
        while (pending.TryPop(out var prefix))
        {
            if (prefix.Edges.Count >= minimum) yield return prefix;
            if (prefix.Edges.Count == maximum) continue;
            foreach (var arc in prefix.End.Outgoing)
            {
                if (arc.To == prefix.End || prefix.Blocked.Contains(arc.To)) continue;
                pending.Push(new Prefix(arc.To, [..prefix.Edges, arc], new(prefix.Blocked) { prefix.End },
                    prefix.Cost.Add(arc.Weight)));
            }
        }
    }

    // Costs in different arithmetic types cannot always be ordered before the next hop.
    // Two depth-first passes retain only the optimum per destination, even if every path ties.
    private static IEnumerable<FoundPath> MixedPrecisionPaths(WeightedNode start, int minimum, int maximum, bool all)
    {
        var best = new Dictionary<WeightedNode, PathCost>();
        foreach (var path in Prefixes(start, minimum, maximum))
            if (!best.TryGetValue(path.End, out var known) || path.Cost.CompareTo(known) < 0)
                best[path.End] = path.Cost;

        foreach (var path in Prefixes(start, minimum, maximum))
        {
            if (!best.TryGetValue(path.End, out var cost) || path.Cost.CompareTo(cost) != 0) continue;
            yield return new FoundPath(path.End.Id, path.End.Table, path.Edges.Select(arc => arc.Step).ToList(), path.Cost.Value);
            if (!all) best.Remove(path.End);
        }
    }

    private readonly record struct HopCost(int Depth, PathCost Cost);

    // At-most-k-hop minima. Store only improvements. Equal-cost prefixes share a label;
    // their distinct relationship rows remain in the incoming adjacency for reconstruction.
    private static Dictionary<WeightedNode, List<HopCost>> Distances(Prefix prefix, int budget)
    {
        var labels = new Dictionary<WeightedNode, List<HopCost>> { [prefix.End] = [new(0, prefix.Cost)] };
        var frontier = new Dictionary<WeightedNode, PathCost> { [prefix.End] = prefix.Cost };
        for (int depth = 1; depth <= budget && frontier.Count > 0; depth++)
        {
            var next = new Dictionary<WeightedNode, PathCost>();
            foreach (var (from, cost) in frontier)
            {
                foreach (var arc in from.Outgoing)
                {
                    if (prefix.Blocked.Contains(arc.To)) continue;
                    var candidate = cost.Add(arc.Weight);
                    if (labels.TryGetValue(arc.To, out var history) && history[^1].Cost.CompareTo(candidate) <= 0) continue;
                    if (!next.TryGetValue(arc.To, out var best) || candidate.CompareTo(best) < 0)
                        next[arc.To] = candidate;
                }
            }
            foreach (var (to, cost) in next)
            {
                if (!labels.TryGetValue(to, out var history)) labels[to] = history = [];
                history.Add(new HopCost(depth, cost));
            }
            frontier = next;
        }
        return labels;
    }

    private static bool TryCostAt(List<HopCost> history, int budget, out PathCost cost)
    {
        // Later labels are cheaper. Most nodes have just one label.
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Depth <= budget)
            {
                cost = history[i].Cost;
                return true;
            }
        cost = default;
        return false;
    }

    // Follow only edges that attain the optimum at the remaining hop budget. Keep a single
    // reverse path on the stack so zero-weight cycles are excluded and LIMIT can stop at any tie.
    private static IEnumerable<FoundPath> TracePaths(WeightedNode target, Prefix prefix,
        Dictionary<WeightedNode, List<HopCost>> labels, int budget, bool checkRoundedTies)
    {
        var seen = new HashSet<WeightedNode> { target };
        var reverse = new List<WeightedArc>();
        var stack = new Stack<(WeightedNode Node, PathCost Cost, int Index)>();
        var optimum = labels[target][^1].Cost;
        stack.Push((target, optimum, 0));
        while (stack.TryPop(out var frame))
        {
            if (frame.Node == prefix.End)
            {
                var cost = prefix.Cost;
                var steps = new List<PathStep>(prefix.Edges.Count + reverse.Count);
                foreach (var arc in prefix.Edges) steps.Add(arc.Step);
                for (int i = reverse.Count - 1; i >= 0; i--)
                {
                    steps.Add(reverse[i].Step);
                    cost = cost.Add(reverse[i].Weight);
                }
                yield return new FoundPath(target.Id, target.Table, steps, cost.Value);
            }
            else if (frame.Index < frame.Node.Incoming.Count && reverse.Count < budget)
            {
                var arc = frame.Node.Incoming[frame.Index];
                stack.Push((frame.Node, frame.Cost, frame.Index + 1));
                if (!seen.Contains(arc.From) && labels.TryGetValue(arc.From, out var history) &&
                    TryCostAt(history, budget - reverse.Count - 1, out var fromCost) &&
                    AttainsOptimum(fromCost.Add(arc.Weight), frame.Cost))
                {
                    seen.Add(arc.From);
                    reverse.Add(arc);
                    stack.Push((arc.From, fromCost, 0));
                }
                continue;
            }
            seen.Remove(frame.Node);
            if (reverse.Count > 0) reverse.RemoveAt(reverse.Count - 1);
        }

        bool AttainsOptimum(PathCost candidate, PathCost bestPrefix)
        {
            if (candidate.Equals(bestPrefix)) return true;
            if (!checkRoundedTies || reverse.Count == 0) return candidate.CompareTo(bestPrefix) == 0;
            // A larger floating-point prefix can tie after rounding on a later edge.
            // Check the suffix in forward addition order before discarding such a path.
            for (int i = reverse.Count - 1; i >= 0; i--)
                candidate = candidate.Add(reverse[i].Weight);
            return candidate.CompareTo(optimum) == 0;
        }
    }
}
