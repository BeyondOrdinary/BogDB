using System.Text.Json;
using BogDb.Core.Main;

if (args.Length == 0)
{
    Console.Error.WriteLine("No command provided.");
    return 1;
}

try
{
    switch (args[0])
    {
        case "replace-sequence-directory-and-exit":
        case "advance-sequence-and-exit":
        {
            var path = args[1];
            if (args.Length == 4)
            {
                Environment.CurrentDirectory = Path.GetDirectoryName(path)!;
                path = Path.GetFileName(path);
            }
            var db = BogDatabase.Open(path);
            var writer = new BogConnection(db);
            writer.BeginWriteTransaction();
            var pending = writer.Query("CREATE (:Pending {id:1})");
            if (!pending.IsSuccess) throw new InvalidOperationException(pending.ErrorMessage);
            if (args.Length == 4) Environment.CurrentDirectory = args[3];
            if (args[0] == "replace-sequence-directory-and-exit")
            {
                try { Directory.Move(path, args[3]); }
                catch (IOException) when (OperatingSystem.IsWindows())
                {
                    // Windows can pin the directory via the open lock file.
                    Console.WriteLine("rename denied");
                    return 0;
                }
                Directory.CreateSymbolicLink(path, args[4]);
                var failed = new BogConnection(db).Query(args[2]);
                if (failed.IsSuccess || !failed.ErrorMessage.Contains("moved or replaced"))
                    throw new InvalidOperationException($"Unexpected sequence result: {failed.ErrorMessage}");
                Console.WriteLine("advance rejected");
                Environment.Exit(0);
            }
            if (args.Length == 5)
            {
                Directory.Delete(args[3]);
                Directory.CreateSymbolicLink(args[3], args[4]);
            }
            var issuer = new BogConnection(db);
            var result = issuer.Query(args[2]);
            if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorMessage);
            Console.WriteLine(result.GetNext().GetValue(0));
            // Exit with the unrelated write transaction still open, bypassing Dispose/checkpoint.
            Environment.Exit(0);
            return 0;
        }
        case "exit-during-checkpoint":
        case "write-and-exit":
        case "alter-and-exit":
        {
            var db = BogDatabase.Open(args[1], args[0] == "alter-and-exit"
                ? new BogDatabaseOptions().WithCheckpointThresholdBytes(0) : null);
            var conn = new BogConnection(db);
            if (args[0] == "alter-and-exit" && args[2] == "after-graph")
                db.RegisterExtensionService("checkpoint-failure", new FailAfterGraphSnapshot());
            else if (args[0] == "alter-and-exit")
                Directory.CreateDirectory(Path.Combine(args[1], args[2]));
            foreach (var statement in args.Skip(args[0] == "alter-and-exit" ? 3 : 2))
            {
                var result = conn.Query(statement);
                if (!result.IsSuccess) throw new InvalidOperationException(statement + " " + result.ErrorMessage);
            }
            if (args[0] == "exit-during-checkpoint")
            {
                db.RegisterExtensionService("exit-after-graph", new ExitAfterGraphSnapshot());
                db.Checkpoint();
                throw new InvalidOperationException("Checkpoint did not reach the persistence participant");
            }
            Environment.Exit(0);
            return 0;
        }
        case "reject-ddl-and-exit":
        {
            using var db = BogDatabase.Open(args[1]);
            using var conn = new BogConnection(db);
            foreach (var query in new[] { "BEGIN TRANSACTION", "CREATE (:P {id:2})" })
            {
                var result = conn.Query(query);
                if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorMessage);
            }
            var rejected = conn.Query(args[2]);
            if (rejected.IsSuccess || !rejected.ErrorMessage.Contains("outside the transaction"))
                throw new InvalidOperationException($"Expected DDL rejection, got '{rejected.ErrorMessage}'");
            var rollback = conn.Query("ROLLBACK");
            if (!rollback.IsSuccess) throw new InvalidOperationException(rollback.ErrorMessage);
            Environment.Exit(0);
            return 0;
        }
        case "writer-hold":
            return await RunWriterHoldAsync(args);
        case "readonly-query":
            return await RunReadOnlyQueryAsync(args);
        default:
            Console.Error.WriteLine($"Unknown command '{args[0]}'.");
            return 1;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.ToString());
    return 1;
}

static async Task<int> RunWriterHoldAsync(string[] args)
{
    if (args.Length < 4)
        throw new ArgumentException("writer-hold requires: <dbPath> <readyFile> <releaseFile>");

    var dbPath = args[1];
    var readyFile = args[2];
    var releaseFile = args[3];

    using var db = BogDatabase.Open(dbPath);
    using var _ = new BogConnection(db);

    Directory.CreateDirectory(Path.GetDirectoryName(readyFile)!);
    await File.WriteAllTextAsync(readyFile, "ready");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (!File.Exists(releaseFile))
    {
        if (sw.ElapsedMilliseconds > 30000)
            throw new TimeoutException($"Timed out waiting for release file '{releaseFile}'.");

        await Task.Delay(100);
    }

    return 0;
}

static async Task<int> RunReadOnlyQueryAsync(string[] args)
{
    if (args.Length < 4)
        throw new ArgumentException("readonly-query requires: <dbPath> <resultFile> <readCommittedRecoveryState>");

    var dbPath = args[1];
    var resultFile = args[2];
    var readCommittedRecoveryState = bool.Parse(args[3]);
    var options = new BogDatabaseOptions()
        .WithReadOnly()
        .WithReadCommittedRecoveryState(readCommittedRecoveryState);

    using var db = BogDatabase.Open(dbPath, options);
    using var conn = new BogConnection(db);
    var result = conn.Query("MATCH (p:Person) RETURN p.id AS id, p.name AS name ORDER BY id");
    if (!result.IsSuccess)
        throw new InvalidOperationException(result.ErrorMessage);

    var rows = new List<Dictionary<string, object?>>();
    while (result.HasNext())
    {
        var row = result.GetNext().GetAsDictionary();
        rows.Add(new Dictionary<string, object?>(row, StringComparer.Ordinal));
    }

    Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
    await File.WriteAllTextAsync(resultFile, JsonSerializer.Serialize(new
    {
        Columns = result.ColumnNames.ToArray(),
        Rows = rows,
    }));

    return 0;
}
internal sealed class FailAfterGraphSnapshot : BogDb.Core.Extension.IDatabasePersistenceParticipant
{
    public void Persist(BogDatabase db) => throw new IOException("Injected failure after graph publication");
}

internal sealed class ExitAfterGraphSnapshot : BogDb.Core.Extension.IDatabasePersistenceParticipant
{
    public void Persist(BogDatabase db) => Environment.Exit(0);
}
