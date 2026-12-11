using BogDb.Core.Main;
using BogDb.Extensions.FTS;
using Xunit;

namespace BogDb.Tests.Main;

public class CatalogValidationTests
{
    [Fact]
    public void FailedDefinitionsLeaveTheOriginalTablesAndIndexDefinitionsIntact()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                new FtsExtension().Load(db);
                conn.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, text STRING)").ThrowIfFailed();
                conn.Query("CREATE REL TABLE R(FROM D TO D)").ThrowIfFailed();
                conn.Query("CREATE (:D {id:1,text:'first'})").ThrowIfFailed();
                foreach (var (kind, definition) in new[] { ("NODE","D(other INT64 PRIMARY KEY)"), ("REL","R(FROM D TO D, extra STRING)") })
                {
                    Assert.Contains("already exists", conn.Query($"CREATE {kind} TABLE {definition}").ErrorMessage);
                    conn.Query($"CREATE {kind} TABLE IF NOT EXISTS {definition}").ThrowIfFailed();
                }
                Assert.Contains("nope", conn.Query("CALL CREATE_FTS_INDEX('D','bad',['text','nope']) RETURN *").ErrorMessage);
                Assert.Null(db.GetExtensionIndexDefinitions("fts"));
                Assert.Single(conn.Query("MATCH (d:D) RETURN d.text"));
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            new FtsExtension().Load(reopened);
            Assert.Null(reopened.GetExtensionIndexDefinitions("fts"));
            Assert.False(reopened.Catalog.GetTableEntry("D")!.ContainsProperty("other"));
            Assert.False(reopened.Catalog.GetTableEntry("R")!.ContainsProperty("extra"));
            Assert.Equal("first", check.Query("MATCH (d:D) RETURN d.text").Single().GetString(0));
            check.Query("CALL CREATE_FTS_INDEX('D','bad',['text']) RETURN *").ThrowIfFailed();
            Assert.Single(check.Query("CALL QUERY_FTS_INDEX('bad','first') RETURN *"));
        }
        finally { Directory.Delete(path, true); }
    }
}
