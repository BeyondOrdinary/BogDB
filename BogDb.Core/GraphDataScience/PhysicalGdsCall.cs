using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Main;

namespace BogDb.Core.GraphDataScience;

/// <summary>
/// Physical operator that runs a registered GDS algorithm and streams its
/// output rows as <see cref="Dictionary{string, object?}"/> tuples.
///
/// C++ parity: The C++ GDS pipeline uses <c>GDSFunction</c> bound as a
/// <c>TableFunction</c> with a morsel-based streaming model. BogDB uses a
/// simpler pull-based model where Execute() runs the full algorithm eagerly
/// and then rows are streamed via <see cref="Next"/>.
///
/// Lifecycle:
/// <code>
///   var op = new PhysicalGdsCall(db, "pagerank", options);
///   while (op.Next(out var row)) { /* process row */ }
/// </code>
/// </summary>
public sealed class PhysicalGdsCall
{
    // ── State ──────────────────────────────────────────────────────────────────

    private readonly string             _algorithmName;
    private readonly GdsCallOptions     _options;
    private readonly BogDatabase       _database;
    private readonly BogDb.Core.Transaction.Transaction? _tx;

    private IEnumerator<GdsResultRow>? _cursor;
    private bool _executed;
    private string? _resultName;

    private readonly GdsResultCache _results;

    // ── Construction ──────────────────────────────────────────────────────────

    /// <param name="database">Active database providing node/rel tables.</param>
    /// <param name="algorithmName">Registered GDS algorithm name (e.g. "pagerank").</param>
    /// <param name="options">Algorithm configuration.</param>
    public PhysicalGdsCall(
        BogDatabase database,
        string algorithmName,
        GdsCallOptions? options = null,
        BogDb.Core.Transaction.Transaction? tx = null)
        : this(database, algorithmName, options, tx, new GdsResultCache()) { }

    internal PhysicalGdsCall(BogDatabase database, string algorithmName, GdsCallOptions? options,
        Transaction.Transaction? tx, GdsResultCache results)
    {
        _results       = results;
        _database      = database;
        _algorithmName = algorithmName;
        _options       = options ?? GdsCallOptions.Defaults;
        _tx            = tx ?? database.GetReadSnapshot();

    }

    // ── Streaming interface ────────────────────────────────────────────────────

    /// <summary>Returns the output columns of the algorithm.</summary>
    public IReadOnlyList<string> OutputColumns
        => GdsRegistry.GetOutputColumns(_algorithmName) ?? Array.Empty<string>();

    /// <summary>
    /// Advances to the next result row. Returns false when exhausted.
    /// Executes the algorithm on the first call.
    /// </summary>
    public bool Next(out Dictionary<string, object?> row)
    {
        if (!_executed) Execute();

        if (_cursor!.MoveNext())
        {
            // Convert GdsResultRow to plain dict
            row = new Dictionary<string, object?>(_cursor.Current.Values,
                StringComparer.OrdinalIgnoreCase);
            return true;
        }
        row = new Dictionary<string, object?>();
        return false;
    }

    /// <summary>Reset the stream back to the beginning without re-executing.</summary>
    public void Reset()
    {
        _cursor?.Dispose();
        _cursor   = null;
        _executed = false;
    }

    // ── Execution ─────────────────────────────────────────────────────────────

    private void Execute()
    {
        _executed = true;
        var graph = BuildGraph();
        var options = _options;
        if (options.SourceNode is { } input)
        {
            var id = graph.Resolve(input) ?? throw new InvalidOperationException(
                "The source node ID is stale or invisible. Resolve the table and primary key again.");
            options = options.WithResolvedSource(id);
        }
        var algo = GdsRegistry.Create(_algorithmName, graph, options);

        if (algo == null)
            throw new InvalidOperationException(
                $"Unknown GDS algorithm: '{_algorithmName}'. " +
                $"Known: {string.Join(", ", GdsRegistry.RegisteredNames)}");

        algo.Execute(options);

        // Cache scalar results for GdsFunctions.cs lookups
        var scalarCache = new Dictionary<NodeId, object?>();
        if (algo.AlgorithmName == "k_hop")
        {
            // k-hop emits one row per reachable target and uses synthetic result row IDs.
            // Its scalar accessor is indexed by the source and returns a count.
            var seeds = options.SourceNode is { } source ? new[] { source } : graph.AllNodes();
            foreach (var seed in seeds) scalarCache[seed] = 0L;
            foreach (var row in algo.GetResults())
                if (NodeId.TryParse(row.Values["source"] as string, out var seed))
                    scalarCache[seed] = (long)scalarCache[seed]! + 1;
        }
        else
        {
            foreach (var row in algo.GetResults())
            {
                if (algo.OutputColumns.Count > 1 &&
                    row.Values.TryGetValue(algo.OutputColumns[1], out var val))
                    scalarCache[row.NodeId] = val;
                else if (algo.OutputColumns.Count > 0 &&
                         row.Values.TryGetValue(algo.OutputColumns[0], out var val2))
                    scalarCache[row.NodeId] = val2;
            }
        }
        _resultName = algo.AlgorithmName;
        _results.Publish(_resultName, scalarCache);
        _cursor = algo.GetResults().GetEnumerator();
    }

    private GraphAdapter BuildGraph()
        => new GraphAdapter(_database.NodeTables, _database.RelTables, _tx, _options.WeightProperty, _database.Catalog);

    // ── Static scalar look-up (for GdsFunctions.cs) ──────────────────────────

    /// <summary>
    /// Retrieves the last computed scalar value for <paramref name="algorithmName"/>
    /// and <paramref name="nodeId"/> from the internally cached results.
    /// Returns null if the algorithm has not been run or the node has no result.
    /// </summary>
    public static object? GetLastScalar(string algorithmName, NodeId nodeId)
        => Function.Gds.GdsFunctions.CurrentResults?.Get(algorithmName, nodeId, Function.Gds.GdsFunctions.CurrentDatabase);

    /// <summary>Read a standalone operator's result after execution.</summary>
    public object? GetScalar(NodeId nodeId) =>
        _resultName != null && GdsNodeKeys.ResolveInput(_database, _tx, nodeId) is { } id
            ? _results.Get(_resultName, id, _database, _tx) : null;

    /// <summary>Clear results for the connection executing the current query.</summary>
    public static void ClearCache() => Function.Gds.GdsFunctions.CurrentResults?.Clear();
}

internal sealed class GdsResultCache
{
    // Results are keyed in the layouts current when they were computed. Layouts records, for each
    // table, which one that was: a rollback since then may have moved the table to a newer layout.
    private sealed record Run(Dictionary<NodeId, object?> Values, Dictionary<(uint Table, Guid Base), Guid> Layouts);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Run> _results =
        new(StringComparer.OrdinalIgnoreCase);

    internal void Publish(string algorithm, Dictionary<NodeId, object?> values)
    {
        var layouts = new Dictionary<(uint, Guid), Guid>();
        foreach (var node in values.Keys) layouts[(node.TableId, GdsLayoutState.BaseOf(node.Layout))] = node.Layout;
        _results[algorithm] = new Run(values, layouts);
    }

    /// <summary>Reads a result for a node resolved to its table's current layout.</summary>
    internal object? Get(string algorithm, NodeId node, BogDatabase? db = null, Transaction.Transaction? tx = null)
    {
        if (!_results.TryGetValue(algorithm, out var run)) return null;
        if (run.Values.TryGetValue(node, out var value)) return value;
        if (db == null || !run.Layouts.TryGetValue((node.TableId, GdsLayoutState.BaseOf(node.Layout)), out var computed) ||
            computed == node.Layout || !GdsNodeKeys.SameRowIn(db, tx ?? db.GetReadSnapshot(), node, computed)) return null;
        return run.Values.GetValueOrDefault(NodeId.InLayout(node.Offset, node.TableId, computed));
    }
    internal void Clear() => _results.Clear();
}

/// <summary>
/// Extension methods for running GDS algorithms from <see cref="BogConnection"/>.
/// </summary>
public static class GdsConnectionExtensions
{
    /// <summary>
    /// Runs a GDS algorithm and returns all rows as a list of dictionaries.
    /// </summary>
    public static List<Dictionary<string, object?>> RunGds(
        this BogConnection conn,
        string algorithmName,
        GdsCallOptions? options = null)
    {
        using var schema = conn.Database.TransactionManager.ReadSchema(conn.ClientContext.ActiveTransaction);
        return Collect(new PhysicalGdsCall(conn.Database, algorithmName, options, conn.GetReadSnapshot(), conn.GdsResults));
    }

    /// <summary>Run with a declared primary key resolved in the algorithm's own snapshot.</summary>
    public static List<Dictionary<string, object?>> RunGds(this BogConnection conn, string algorithmName,
        string sourceTable, object sourceKey, GdsCallOptions? options = null)
    {
        var source = new GdsNodeKey(sourceTable, sourceKey);
        using var schema = conn.Database.TransactionManager.ReadSchema(conn.ClientContext.ActiveTransaction);
        var tx = conn.GetReadSnapshot();
        var resolved = (options ?? GdsCallOptions.Defaults).WithSource(GdsNodeKeys.Require(conn.Database, tx, source));
        return Collect(new PhysicalGdsCall(conn.Database, algorithmName, resolved, tx, conn.GdsResults));
    }

    /// <summary>Resolve a primary key in the current snapshot. Returns null for a missing node.</summary>
    public static NodeId? GetGdsNodeId(this BogConnection conn, string table, object primaryKey)
    {
        using var schema = conn.Database.TransactionManager.ReadSchema(conn.ClientContext.ActiveTransaction);
        return GdsNodeKeys.Lookup(conn.Database, conn.GetReadSnapshot(), new GdsNodeKey(table, primaryKey));
    }

    /// <summary>Resolve an algorithm node ID in the current snapshot. Returns null for an invisible row.</summary>
    public static GdsNodeKey? GetGdsNodeKey(this BogConnection conn, NodeId nodeId)
    {
        using var schema = conn.Database.TransactionManager.ReadSchema(conn.ClientContext.ActiveTransaction);
        return GdsNodeKeys.Lookup(conn.Database, conn.GetReadSnapshot(), nodeId);
    }

    private static List<Dictionary<string, object?>> Collect(PhysicalGdsCall op)
    {
        var rows = new List<Dictionary<string, object?>>();
        while (op.Next(out var row)) rows.Add(row);
        return rows;
    }

    /// <summary>
    /// Runs a GDS algorithm and returns the scalar result for a specific node ID.
    /// </summary>
    public static object? RunGdsScalar(
        this BogConnection conn,
        string algorithmName,
        NodeId nodeId,
        GdsCallOptions? options = null)
    {
        var op = new PhysicalGdsCall(conn.Database, algorithmName, options, conn.GetReadSnapshot(), conn.GdsResults);
        op.Next(out _); // The first pull executes the algorithm and publishes all of its scalars.
        return op.GetScalar(nodeId);
    }
}
