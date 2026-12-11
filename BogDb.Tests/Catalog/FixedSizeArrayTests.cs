using BogDb.Core.Common;
using BogDb.Core.Main;
using BogDb.Core.Processor.Operator.Persistent.Reader.CSV;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Catalog;

/// <summary>
/// Fixed-size array types such as FLOAT[3] and INT64[3][2], as in Kùzu, and COPY of list columns.
/// </summary>
public class FixedSizeArrayTests : IDisposable
{
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
        {
            if (File.Exists(path)) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private string Csv(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bogdb-array-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        _paths.Add(path);
        return path;
    }

    private static List<object?> Values(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var values = new List<object?>();
        while (result.HasNext()) values.Add(result.GetNext().GetValue(0));
        return values;
    }

    private static string Error(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.False(result.IsSuccess, $"Expected '{query}' to fail.");
        return result.ErrorMessage!;
    }

    private static double[] Doubles(object? value) =>
        ((System.Collections.IEnumerable)value!).Cast<object>().Select(Convert.ToDouble).ToArray();

    [Theory]
    [InlineData("FLOAT[3]", LogicalTypeID.FLOAT, new[] { 3 })]
    [InlineData("FLOAT[]", LogicalTypeID.FLOAT, new[] { 0 })]
    [InlineData("INT64[3][2]", LogicalTypeID.INT64, new[] { 2, 3 })]
    [InlineData("DOUBLE[][4]", LogicalTypeID.DOUBLE, new[] { 4, 0 })]
    public void DescriptorRecordsEachDimensionOutermostFirst(string type, LogicalTypeID leaf, int[] sizes)
    {
        var descriptor = DeclaredTypeDescriptor.Parse(type);
        Assert.Equal(LogicalTypeID.LIST, descriptor.RuntimeType);
        Assert.Equal(leaf, descriptor.LeafType);
        Assert.Equal(sizes.Length, descriptor.ListDepth);
        Assert.Equal(sizes.Select(s => s == 0 ? (int?)null : s), descriptor.Dimensions);
    }

    [Theory]
    [InlineData("FLOAT[0]")]
    [InlineData("FLOAT[-1]")]
    [InlineData("FLOAT[x]")]
    [InlineData("3[2]")]
    public void DescriptorRejectsInvalidSizes(string type) =>
        Assert.Throws<InvalidOperationException>(() => DeclaredTypeDescriptor.Parse(type));

    [Fact]
    public void WritesMustMatchTheDeclaredLength()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, a FLOAT[3])").ThrowIfFailed();
        c.Query("CREATE (:T {id: 1, a: [1, 2, 3]})").ThrowIfFailed();

        Assert.Contains("expects 3 elements but got 2", Error(c, "CREATE (:T {id: 2, a: [1.0, 2.0]})"));
        Assert.Contains("expects 3 elements but got 4", Error(c, "CREATE (:T {id: 3, a: [1, 2, 3, 4]})"));
        Assert.Contains("expects 3 elements but got 1", Error(c, "MATCH (t:T {id: 1}) SET t.a = [9.0]"));
        Assert.Contains("expects 3 elements but got 1", Error(c, "MERGE (t:T {id: 4}) ON CREATE SET t.a = [1.0]"));

        c.Query("MATCH (t:T {id: 1}) SET t.a = [7, 8, 9]").ThrowIfFailed();
        c.Query("CREATE (:T {id: 5})").ThrowIfFailed();
        var values = Values(c, "MATCH (t:T) RETURN t.a ORDER BY t.id");
        Assert.Equal(new[] { 7.0, 8.0, 9.0 }, Doubles(values[0]));
        Assert.Null(values[1]);
        Assert.Equal(new object?[] { 1L, 5L }, Values(c, "MATCH (t:T) RETURN t.id ORDER BY t.id"));
    }

    [Fact]
    public void TheCSharpWriteApiChecksTheDeclaredLength()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, a FLOAT[2])").ThrowIfFailed();

        c.BeginWriteTransaction();
        var error = Assert.Throws<InvalidOperationException>(() =>
            c.UpsertNode("T", 1L, new Dictionary<string, object> { ["id"] = 1L, ["a"] = new List<object> { 1.0 } }));
        Assert.Contains("expects 2 elements but got 1", error.Message);
        c.UpsertNode("T", 2L, new Dictionary<string, object> { ["id"] = 2L, ["a"] = new List<object> { 1.0, 2.0 } });
        c.Commit();

        Assert.Equal(new[] { 1.0, 2.0 }, Doubles(Values(c, "MATCH (t:T) RETURN t.a").Single()));
    }

    [Fact]
    public void NestedArraysCheckEveryLevel()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        // Two lists of three values: the last suffix is the outer level.
        c.Query("CREATE NODE TABLE M(id INT64 PRIMARY KEY, m INT64[3][2])").ThrowIfFailed();
        c.Query("CREATE (:M {id: 1, m: [[1, 2, 3], [4, 5, 6]]})").ThrowIfFailed();

        Assert.Contains("expects 3 elements but got 2", Error(c, "CREATE (:M {id: 2, m: [[1, 2], [3, 4], [5, 6]]})"));
        Assert.Contains("expects 2 elements but got 1", Error(c, "CREATE (:M {id: 3, m: [[1, 2, 3]]})"));
    }

    [Fact]
    public void TheDeclaredTypeSurvivesReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bogdb-array-db-{Guid.NewGuid():N}");
        _paths.Add(path);
        using (var db = BogDatabase.Open(path))
        using (var c = new BogConnection(db))
        {
            c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, a FLOAT[2])").ThrowIfFailed();
            c.Query("CREATE (:T {id: 1, a: [0.5, 1.5]})").ThrowIfFailed();
        }

        using (var db = BogDatabase.Open(path))
        using (var c = new BogConnection(db))
        {
            Assert.Equal(new[] { 0.5, 1.5 }, Doubles(Values(c, "MATCH (t:T) RETURN t.a").Single()));
            Assert.Contains("FLOAT[2]", TableInfoTypes(c));
            Assert.Contains("expects 2 elements but got 3", Error(c, "CREATE (:T {id: 2, a: [1, 2, 3]})"));
        }
    }

    private static List<string> TableInfoTypes(BogConnection c)
    {
        var result = c.Query("CALL table_info('T') RETURN *");
        var types = new List<string>();
        while (result.HasNext()) types.Add(result.GetNext().GetValue(2)!.ToString()!);
        return types;
    }

    [Fact]
    public void AlterAddAcceptsAListDefaultOfTheDeclaredLength()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE (:T {id: 1})").ThrowIfFailed();

        c.Query("ALTER TABLE T ADD b DOUBLE[2] DEFAULT [0.5, 0.5]").ThrowIfFailed();
        Assert.Equal(new[] { 0.5, 0.5 }, Doubles(Values(c, "MATCH (t:T) RETURN t.b").Single()));
        Assert.Contains("expects 2 elements but got 1", Error(c, "ALTER TABLE T ADD c DOUBLE[2] DEFAULT [0.5]"));
    }

    [Fact]
    public void CastConvertsToListAndArrayTypes()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        Assert.Equal(new[] { 1.0, 2.0, 3.0 }, Doubles(Values(c, "RETURN CAST([1, 2, 3] AS FLOAT[3])").Single()));
        Assert.Equal(new[] { 1.0, 2.0 }, Doubles(Values(c, "RETURN CAST([1, 2] AS DOUBLE[])").Single()));
        Assert.Equal(new[] { 1.0, 2.0 }, Doubles(Values(c, "RETURN CAST('[1, 2]' AS DOUBLE[2])").Single()));
        Assert.Null(Values(c, "RETURN CAST([1, 2] AS FLOAT[3])").Single());
    }

    [Fact]
    public void VectorIndexesWorkOnArrayColumns()
    {
        using var db = BogDatabase.CreateInMemory();
        new VectorExtension().Load(db);
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, e FLOAT[2])").ThrowIfFailed();
        c.Query("CREATE (:D {id: 1, e: [1.0, 0.0]}), (:D {id: 2, e: [0.0, 1.0]})").ThrowIfFailed();
        c.Query("CALL create_vector_index('D', 'v', 'e', 'cosine') RETURN *").ThrowIfFailed();

        var result = c.Query("CALL query_vector_index('D', 'v', [0.9, 0.1], 1) RETURN id");
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.HasNext());
        Assert.Equal(1L, result.GetNext().GetValue(0));
    }

    [Fact]
    public void CopyReadsQuotedAndUnquotedListCells()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, l FLOAT[], a INT64[2][2], s STRING)").ThrowIfFailed();
        var path = Csv(
            "id,l,a,s\n" +
            "1,\"[1.5, 2.5]\",\"[[1,2],[3,4]]\",\"one, with a comma\"\n" +
            "2,[0.5],[[5,6],[7,8]],plain\n" +
            "3,,,\"two\nlines and \"\"quotes\"\"\"\n");
        c.Query($"COPY T FROM '{path}' (header=true)").ThrowIfFailed();

        var rows = Values(c, "MATCH (t:T) RETURN [t.l, t.a, t.s] ORDER BY t.id")
            .Select(v => ((System.Collections.IEnumerable)v!).Cast<object?>().ToArray()).ToArray();
        Assert.Equal(new[] { 1.5, 2.5 }, Doubles(rows[0][0]));
        Assert.Equal("one, with a comma", rows[0][2]);
        Assert.Equal(new[] { 0.5 }, Doubles(rows[1][0]));
        Assert.Equal(new[] { 7.0, 8.0 }, Doubles(((System.Collections.IEnumerable)rows[1][1]!).Cast<object>().Last()));
        Assert.Null(rows[2][0]);
        Assert.Null(rows[2][1]);
        Assert.Equal("two\nlines and \"quotes\"", rows[2][2]);
    }

    [Fact]
    public void CopyChecksArrayLengthsAndRollsBack()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, a FLOAT[3])").ThrowIfFailed();
        var path = Csv("id,a\n1,\"[1,2,3]\"\n2,\"[1,2]\"\n");

        Assert.Contains("expects 3 elements but got 2", Error(c, $"COPY T FROM '{path}' (header=true)"));
        Assert.Empty(Values(c, "MATCH (t:T) RETURN t.id"));
    }

    [Fact]
    public void CopyRelReadsListProperties()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE N(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE R(FROM N TO N, w DOUBLE[2])").ThrowIfFailed();
        c.Query("CREATE (:N {id: 1}), (:N {id: 2})").ThrowIfFailed();
        var path = Csv("from_id,to_id,w\n1,2,\"[0.25, 0.75]\"\n");
        c.Query($"COPY R FROM '{path}' (header=true)").ThrowIfFailed();

        Assert.Equal(new[] { 0.25, 0.75 }, Doubles(Values(c, "MATCH ()-[r:R]->() RETURN r.w").Single()));
    }

    [Fact]
    public void SplitterHonoursQuotesAndListBrackets()
    {
        Assert.Equal(["a", "b, c", "d"], CsvRecordSplitter.Split("a,\"b, c\",d"));
        Assert.Equal(["1", "[1", "2]"], CsvRecordSplitter.Split("1,[1,2]"));
        Assert.Equal(["1", "[1,2]"], CsvRecordSplitter.Split("1,[1,2]", isListColumn: i => i == 1));
        Assert.Equal(["x", "say \"hi\""], CsvRecordSplitter.Split("x,\"say \"\"hi\"\"\""));
        Assert.Equal(["", ""], CsvRecordSplitter.Split(","));
        Assert.Throws<InvalidOperationException>(() => CsvRecordSplitter.Split("\"open"));
    }
}
