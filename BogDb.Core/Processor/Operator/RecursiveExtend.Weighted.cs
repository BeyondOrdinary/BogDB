using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator;

public sealed partial class RecursiveExtend
{
    private sealed record WeightedPath((string Table, object Id) Node, PathCost Cost,
        WeightedPath? Parent = null, PathStep Step = default)
    {
        public bool Visits((string Table, object Id) node)
        {
            for (var p = this; p != null; p = p.Parent)
                if (p.Node.Equals(node))
                    return true;
            return false;
        }

        public FoundPath Materialize()
        {
            var steps = new List<PathStep>();
            for (var p = this; p.Parent != null; p = p.Parent)
                steps.Add(p.Step);
            steps.Reverse();
            return new FoundPath(Node.Id, Node.Table, steps, Cost.Value);
        }
    }

    // Visit paths in hop order. A cheaper prefix with more hops cannot displace a
    // shorter prefix until the shorter one has had its chance to expand.
    private IEnumerable<FoundPath> WeightedPathsByPrefix(object startId, string startTableName,
        ExecutionContext context, bool all)
    {
        var start = new WeightedPath((startTableName, startId), default);
        var frontier = new List<WeightedPath> { start };
        var bestPrefix = new Dictionary<(string, object), PathCost>();
        var winners = new Dictionary<(string, object), List<WeightedPath>>();

        for (long depth = 0; frontier.Count != 0; depth++)
        {
            var next = new List<WeightedPath>();
            foreach (var path in frontier.OrderBy(p => p.Cost))
            {
                // With a minimum above one, a shorter prefix may finish too early.
                // Otherwise, a cheaper prefix at the same or a smaller depth dominates.
                // ALL must still expand equal-cost prefixes, including zero-weight ties.
                if (_lowerBound <= 1)
                {
                    if (bestPrefix.TryGetValue(path.Node, out var best))
                    {
                        var comparison = path.Cost.CompareTo(best);
                        if (comparison > 0 || (comparison == 0 && !all))
                            continue;
                    }
                    bestPrefix[path.Node] = path.Cost;
                }

                if (depth >= _lowerBound)
                {
                    if (!winners.TryGetValue(path.Node, out var matches) || path.Cost.CompareTo(matches[0].Cost) < 0)
                        winners[path.Node] = [path];
                    else if (all && path.Cost.CompareTo(matches[0].Cost) == 0)
                        matches.Add(path);
                }
                if (depth == _upperBound)
                    continue;

                foreach (var step in NextSteps(path.Node.Id, path.Node.Table, context))
                {
                    var cost = path.Cost.Add(ReadWeight(step));
                    var node = (step.NodeTableName, step.NodeId);
                    if (!path.Visits(node))
                        next.Add(new WeightedPath(node, cost, path, step));
                }
            }
            frontier = next;
        }
        foreach (var paths in winners.Values)
            foreach (var path in paths)
                yield return path.Materialize();
    }

    private PathCost ReadWeight(PathStep step)
    {
        var property = _queryRel.WeightProperty!;
        var properties = _database.NormalizeRelPropertiesForRead(step.Row.TableName, step.RelProperties);
        if (!properties.TryGetValue(property, out var raw) || TypeCoercionHelper.Normalize(raw) is not { } value)
            throw new InvalidOperationException(
                $"WSHORTEST needs a value of {property} on every {step.Row.TableName} relationship it crosses.");

        if (value is long l && l >= 0)
            return new PathCost((ulong)l, null);
        if (value is ulong u)
            return new PathCost(u, null);
        var weight = TypeCoercionHelper.ToDouble(value);
        if (!(weight >= 0))
            throw new InvalidOperationException($"WSHORTEST needs non-negative weights, but {property} is {weight}.");
        return new PathCost(0, weight);
    }

    // An integral path has at most Int32.MaxValue hops of at most UInt64.MaxValue.
    // Keep its sum exact. Floating-point paths retain their DOUBLE arithmetic.
    private readonly record struct PathCost(UInt128 Integer, double? Floating) : IComparable<PathCost>
    {
        public double AsDouble => Floating ?? (double)Integer;
        public object Value => Floating.HasValue ? (object)Floating.Value :
            Integer <= long.MaxValue ? (object)(long)Integer : Integer;

        public PathCost Add(PathCost weight) => Floating.HasValue || weight.Floating.HasValue
            ? new PathCost(0, AsDouble + weight.AsDouble)
            : new PathCost(Integer + weight.Integer, null);

        public int CompareTo(PathCost other)
        {
            if (Floating is double left)
                return other.Floating is double right ? left.CompareTo(right) : -CompareIntegral(other.Integer, left);
            return other.Floating is double number ? CompareIntegral(Integer, number) : Integer.CompareTo(other.Integer);
        }

        private static int CompareIntegral(UInt128 integer, double number)
        {
            if (number >= (double)UInt128.MaxValue)
                return -1;
            var comparison = integer.CompareTo((UInt128)number);
            return comparison == 0 && number != Math.Truncate(number) ? -1 : comparison;
        }
    }
}
