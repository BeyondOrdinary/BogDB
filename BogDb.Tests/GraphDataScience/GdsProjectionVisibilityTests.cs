using BogDb.Core.GraphDataScience;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.GraphDataScience;

public class GdsProjectionVisibilityTests
{
    [Theory]
    [InlineData("delete")]
    [InlineData("detach")]
    [InlineData("relationship")]
    [InlineData("recreate")]
    [InlineData("rollback")]
    public void AlgorithmsAgreeWithCypherInEachSnapshot(string mutation)
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var older = new BogConnection(db);
        void Write(string q) => writer.Query(q).ThrowIfFailed();
        Write("CREATE NODE TABLE D(id INT64 PRIMARY KEY, slot INT64)");
        Write("CREATE REL TABLE L(FROM D TO D)");
        Write("CREATE (:D {id:0,slot:0}), (:D {id:1,slot:1}), (:D {id:42,slot:2})");
        Write("MATCH (a:D {id:0}), (b:D {id:1}) CREATE (a)-[:L]->(b)");
        Write("MATCH (a:D {id:42}), (b:D {id:0}) CREATE (a)-[:L]->(b)");
        older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        writer.BeginWriteTransaction();
        if (mutation == "relationship")
            Write("MATCH (:D {id:0})-[r:L]->(:D {id:1}) DELETE r");
        else if (mutation == "delete")
        {
            // A plain DELETE needs the node's relationships gone first.
            Write("MATCH (:D {id:0})-[r:L]->(:D {id:1}) DELETE r");
            Write("MATCH (d:D {id:1}) DELETE d");
        }
        else
            Write("MATCH (d:D {id:1}) DETACH DELETE d");
        if (mutation == "recreate")
        {
            Write("CREATE (:D {id:1,slot:3})");
            Write("MATCH (a:D {id:1}), (b:D {id:42}) CREATE (a)-[:L]->(b)");
        }
        CheckAlgorithms(writer);
        if (mutation == "rollback") writer.Rollback();
        else writer.Commit();
        CheckAlgorithms(older);
        CheckAlgorithms(writer);
    }

    [Fact]
    public void EqualKeysInDifferentTablesUseDeclaredEndpoints()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        foreach (var query in new[] {
            "CREATE NODE TABLE A(id STRING PRIMARY KEY)", "CREATE NODE TABLE B(id STRING PRIMARY KEY)",
            "CREATE REL TABLE R(FROM B TO A)",
            "CREATE (:A {id:'0:0'}), (:B {id:'0:0'})",
            "MATCH (a:A), (b:B) CREATE (b)-[:R]->(a)" })
            c.Query(query).ThrowIfFailed();
        Assert.Empty(c.RunGds("k_hop", new GdsCallOptions { SourceNode = new NodeId(0, 0) }));
        var row = Assert.Single(c.RunGds("k_hop", new GdsCallOptions { SourceNode = new NodeId(0, 1) }));
        Assert.Equal("0:0", row["node"]);
        c.Query("MATCH (a:A) DETACH DELETE a").ThrowIfFailed();
        Assert.Empty(c.RunGds("sssp", new GdsCallOptions { SourceNode = new NodeId(0, 0), MaxDegreeOfParallelism = 1 }));
    }

    public static IEnumerable<object[]> AlgorithmNames => GdsRegistry.RegisteredNames.Append("page_rank")
        .Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(AlgorithmNames))]
    public void PositionalAndNamedCallsAgreeAcrossTables(string name)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        foreach (var q in new[] { "CREATE NODE TABLE A(id INT64 PRIMARY KEY)", "CREATE NODE TABLE B(id INT64 PRIMARY KEY)",
            "CREATE REL TABLE L(FROM A TO B)", "CREATE REL TABLE R(FROM B TO B)",
            "CREATE (:A {id:0}),(:A {id:1}),(:B {id:0}),(:B {id:1})",
            "MATCH (a:A {id:0}),(b:B {id:0}) CREATE (a)-[:L]->(b)",
            "MATCH (b:B {id:0}),(d:B {id:1}) CREATE (b)-[:R]->(d)" }) c.Query(q).ThrowIfFailed();
        (string positional, string named) = name switch
        {
            "page_rank" or "pagerank" => ("7,0.7,0.0001,1", "maxIterations:=7,damping:=0.7,tolerance:=0.0001,concurrency:=1"),
            "wcc" or "weakly_connected_components" => ("1", "concurrency:=1"),
            "k_hop" or "k_hop_neighbors" or "variable_length_path" or "var_length_path" =>
                ("'0',1,'OUT',1", "source:='0',maxHops:=1,direction:='OUT',concurrency:=1"),
            "delta_stepping" or "sssp_delta" =>
                ("'0',NULL,'OUT',1", "source:='0',direction:='OUT',concurrency:=1"),
            _ => ("'0',NULL,'OUT',2,1", "source:='0',direction:='OUT',maxHops:=2,concurrency:=1")
        };
        var rows = c.Query($"CALL {name}({positional}) RETURN *").ThrowIfFailed().Select(r => r.GetAsDictionary()).ToArray();
        Assert.NotEmpty(rows);
        Assert.Equal(rows.Select(Format).Order(), c.Query($"CALL {name}({named}) YIELD *").ThrowIfFailed()
            .Select(r => Format(r.GetAsDictionary())).Order());
        if (name is "k_hop" or "k_hop_neighbors")
            Assert.Equal("1:0", Assert.Single(rows)["node"]);
        if (name is "wcc" or "weakly_connected_components")
        {
            var expected = rows.ToDictionary(r => (string)r["node"]!, r => Convert.ToInt64(r["component_id"]));
            Assert.Equal(2, expected.Values.Distinct().Count());
            Assert.Equal(expected["0:0"], expected["1:1"]);
            Assert.NotEqual(expected["0:0"], expected["0:1"]);
            foreach (var row in c.RunGds("wcc", new GdsCallOptions { MaxDegreeOfParallelism = 2 }))
            {
                var node = (string)row["node"]!;
                Assert.Equal(expected[node], row["component_id"]);
                Assert.Equal(expected[node], c.Query($"RETURN wcc_component('{node}')").ThrowIfFailed().Single().GetInt64(0));
            }
        }
    }

    [Theory]
    [MemberData(nameof(AlgorithmNames))]
    public void KeyBasedCallsAndDirectRunsUseTheSameSource(string name)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        foreach (var sql in new[] { "CREATE NODE TABLE A(id INT64 PRIMARY KEY)", "CREATE NODE TABLE B(id INT64 PRIMARY KEY)",
            "CREATE REL TABLE R(FROM B TO A)", "CREATE (:A {id:42}), (:B {id:42})",
            "MATCH (b:B),(a:A) CREATE (b)-[:R]->(a)" }) c.Query(sql).ThrowIfFailed();
        var source = c.GetGdsNodeId("B", 42L)!.Value;
        Assert.NotEqual(c.GetGdsNodeId("A", 42L), source);
        var canonical = name == "page_rank" ? "pagerank" : name;
        var expected = c.RunGds(canonical, new GdsCallOptions { SourceNode = source, MaxDegreeOfParallelism = 1 })
            .Select(Format).Order().ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, c.RunGds(canonical, "B", 42L, GdsCallOptions.Sequential).Select(Format).Order());
        Assert.Equal(expected, c.Query($"CALL {name}(source_key:=42,source_table:='B',concurrency:=1) RETURN *")
            .ThrowIfFailed().Select(r => Format(r.GetAsDictionary())).Order());
    }

    [Theory]
    [InlineData("INT64", "42")]
    [InlineData("STRING", "'42'")]
    [InlineData("SERIAL", "0")]
    public void KeyResolutionTracksSnapshotAndReopen(string type, string literal)
    {
        string path = Directory.CreateTempSubdirectory().FullName;
        object key = type == "STRING" ? "42" : long.Parse(literal);
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var c = new BogConnection(db))
            using (var older = new BogConnection(db))
            {
                c.Query($"CREATE NODE TABLE D(pk {type} PRIMARY KEY)").ThrowIfFailed();
                c.Query(type == "SERIAL" ? "CREATE (:D)" : $"CREATE (:D {{pk:{literal}}})").ThrowIfFailed();
                older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
                var original = older.GetGdsNodeId("d", key)!.Value;
                c.Query("MATCH (d:D) DELETE d").ThrowIfFailed();
                Assert.Null(c.GetGdsNodeKey(original));
                Assert.Null(c.GetGdsNodeId("D", key));
                c.Query($"CREATE (:D {{pk:{literal}}})").ThrowIfFailed();
                var replacement = c.GetGdsNodeId("D", key)!.Value;
                Assert.NotEqual(original, replacement);
                Assert.Equal(new GdsNodeKey("D", key), c.GetGdsNodeKey(replacement));
                Assert.Null(older.GetGdsNodeKey(replacement));
                Assert.Equal(original, older.GetGdsNodeId("D", key));
                Assert.Equal(new GdsNodeKey("D", key), older.GetGdsNodeKey(original));
                older.Commit();
                db.Checkpoint();
                Assert.Equal(new GdsNodeKey("D", key), c.GetGdsNodeKey(c.GetGdsNodeId("D", key)!.Value));
            }
            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            Assert.Equal(new GdsNodeKey("D", key), reader.GetGdsNodeKey(reader.GetGdsNodeId("D", key)!.Value));
            Assert.False(reader.Query("CALL k_hop(source_key:=42) RETURN *").IsSuccess);
            Assert.False(reader.Query("CALL k_hop(source_table:='D') RETURN *").IsSuccess);
            Assert.False(reader.Query($"CALL k_hop('0',source_table:='D',source_key:={literal}) RETURN *").IsSuccess);
            Assert.False(reader.Query("CALL k_hop(source_table:='Missing',source_key:=1) RETURN *").IsSuccess);
        }
        finally { Directory.Delete(path, true); }
    }

    private static void CheckAlgorithms(BogConnection reader)
    {
        var nodes = reader.Query("MATCH (d:D) RETURN d.slot ORDER BY d.slot").ThrowIfFailed()
            .Select(r => new NodeId((ulong)r.GetInt64(0))).ToArray();
        var edges = reader.Query("MATCH (a:D)-[:L]->(b:D) RETURN a.slot,b.slot").ThrowIfFailed()
            .Select(r => new GdsEdge(new NodeId((ulong)r.GetInt64(0)), new NodeId((ulong)r.GetInt64(1)))).ToArray();
        var reference = new CypherGraph(nodes, edges);
        Assert.Equal(edges.Where(e => e.Source == new NodeId(0)).Select(e => e.Target.ToString()).Distinct().Order(),
            reader.Query("CALL k_hop('0',1) RETURN *").ThrowIfFailed().Where(r => Convert.ToInt64(r.GetAsDictionary()["hops"]) == 1)
                .Select(r => r.GetAsDictionary()["node"]?.ToString()).Order());
        foreach (int workers in new[] { 1, 2 })
        {
            var options = new GdsCallOptions { MaxDegreeOfParallelism = workers, SourceNode = new NodeId(0), MaxHops = 3 };
            foreach (var name in new[] { "k_hop", "wcc", "pagerank", "sssp" })
            {
                var algorithm = GdsRegistry.Create(name, reference, options)!;
                algorithm.Execute(options);
                var expected = algorithm.GetResults().Select(r => Format(r.Values)).Order();
                var actual = reader.RunGds(name, options).Select(r => Format(r)).Order();
                Assert.Equal(expected, actual);
            }
        }
    }

    private static string Format(IReadOnlyDictionary<string, object?> row) =>
        string.Join("|", row.OrderBy(p => p.Key).Select(p => p.Value is double d ? d.ToString("G10") : p.Value?.ToString()));

    private sealed class CypherGraph(NodeId[] nodes, GdsEdge[] edges) : IGraph
    {
        public string? WeightProperty => null;
        public long NodeCount => nodes.Length;
        public IEnumerable<NodeId> AllNodes() => nodes;
        public IReadOnlyDictionary<string, object?>? GetNodeProperties(NodeId id) => null;
        public IEnumerable<GdsEdge> GetOutEdges(NodeId src) => edges.Where(e => e.Source == src);
        public IEnumerable<GdsEdge> GetInEdges(NodeId dst) => edges.Where(e => e.Target == dst);
        public IEnumerable<GdsEdge> GetBothEdges(NodeId n) => edges.Where(e => e.Source == n || e.Target == n);
        public long OutDegree(NodeId n) => GetOutEdges(n).Count();
        public long InDegree(NodeId n) => GetInEdges(n).Count();
    }
}
