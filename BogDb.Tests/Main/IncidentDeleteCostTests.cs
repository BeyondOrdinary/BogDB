using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Main;

public class IncidentDeleteCostTests
{
    private sealed class Key(int value, Action onHash)
    {
        public override int GetHashCode()
        {
            onHash();
            return value;
        }
    }

    [Fact]
    public void RemovingTwoIncidentRowsDoesBoundedKeyWorkOnALargeTable()
    {
        using var db = BogDatabase.CreateInMemory();
        using var connection = new BogConnection(db);
        int hashes = 0;
        var keys = Enumerable.Range(0, 2049).Select(i => new Key(i, () => hashes++)).ToArray();
        var table = new RelTableData("D", "D");
        for (int i = 1; i < keys.Length; i++)
            table.Insert(new EdgeKey(keys[i - 1], keys[i]), new());

        connection.BeginWriteTransaction();
        var tx = connection.ClientContext.ActiveTransaction!;
        hashes = 0;
        table.RemoveIncident(tx, keys[1024], null, outgoing: true, incoming: true);
        Assert.InRange(hashes, 1, 64);
        Assert.Equal(2046, table.EnumerateRows(tx).Count());
        connection.Rollback();
        Assert.Equal(2048, table.EnumerateRows().Count());
    }
}
