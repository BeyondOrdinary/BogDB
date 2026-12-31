# Changelog

All notable changes to BogDB are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.4.0] - 2026-12-30

A read-only ACOP tool for replies to blackboard requests. The database engine is unchanged from 2.3.2.

### Added

- `BogDB.Acop.Mcp.Server`: `acop_read_blackboard_entry` reads one blackboard entry and the entry that superseded it, so an agent can read the answer to a request it posted. The coordination middleware must provide `GET /blackboard/entry`.

## [2.3.2] - 2026-12-11

Deleting unwound relationships by row, streaming weighted shortest paths, and integers stored in `DOUBLE` columns as doubles.

### Fixed

- `UNWIND rels(p) AS r DELETE r` deletes the selected relationship by row identity, preserving its parallel siblings.
- Weighted shortest-path queries share traversal work across tied prefixes and stream matching paths as they are requested. This reduces memory use on dense graphs, including queries with a hop limit or `LIMIT`.
- An integer written to a `DOUBLE` or `FLOAT` property is stored as a double. Previously a relationship table that already held a fractional value rejected `CREATE (a)-[:R {w: 2}]->(b)` with "Object must be of type Int64", and node columns mixed integer and double values.

## [2.3.1] - 2026-12-11

Fixes to the 2.3.0 path types, path identity, `CASE` evaluation and variance precision.

### Fixed

- Shortest paths honor exact one-hop bounds. Weighted searches preserve feasible paths under hop limits, include zero-weight ties in `ALL WSHORTEST`, and validate traversed weights. Integer weights retain their precision during selection and in `cost(p)`.
- `SHORTEST` and `ALL SHORTEST` report an error if their lower bound differs from 1.
- `TRAIL`, `is_trail(p)`, `is_acyclic(p)`, and `rels(p)` distinguish parallel relationships and nodes with the same key in different tables.
- `CASE` evaluates only the selected result. An unused branch can no longer advance a sequence or raise an arithmetic error.
- Variance and standard deviation preserve differences between adjacent large `INT64` values.

## [2.3.0] - 2026-12-11

Query correctness: simple `CASE`, path types such as `SHORTEST` and `WSHORTEST`, path functions, standard deviation and variance aggregates, and INT64 arithmetic. Behavior changes affect unknown functions, integer overflow and division by zero, and the values `nodes(p)` and `rels(p)` return. Review **Changed** before upgrading.

### Added

- `stddev_samp`, `stddev_pop`, `var_samp` and `var_pop` aggregates.
- `cost(p)` returns the total weight of a path found by `WSHORTEST`.
- `properties(list, 'key')` returns one property of each node or relationship in a list, such as `properties(nodes(p), 'name')`.

### Changed

Behavior changes that match Kùzu. Review them before upgrading:

- Calling a function that does not exist is an error, such as "Function NO_SUCH_FUNCTION does not exist." Previously it returned null, and an unknown aggregate returned one null per row.
- INT64 arithmetic that overflows is an error, such as "Value 9223372036854775807 + 1 is not within INT64 range." Integer division or modulo by zero is an error ("Divide by zero.", "Modulo by zero."). Previously overflow wrapped around and `1 / 0` returned 0. Floating-point division follows IEEE 754, so `1.0 / 0` is infinity instead of NaN.
- `nodes(p)` and `rels(p)` return the nodes and relationships of a path, with their properties, instead of node keys and internal edge keys. `UNWIND nodes(p) AS n RETURN n.name` and `list_transform(nodes(p), n -> n.name)` now work.

### Fixed

- A simple `CASE x WHEN v THEN … END` compares `x` with each `WHEN` value. Previously the parser read every simple CASE as a searched one, so it always took the `ELSE` branch or returned null.
- Variable-length patterns honor their path type. `SHORTEST` returns one path of the fewest hops to each destination and `ALL SHORTEST` every such path; previously both returned every path. `WSHORTEST(prop)` and `ALL WSHORTEST(prop)` minimize the sum of a non-negative relationship property. `TRAIL` allows repeated nodes but not repeated relationships, and `ACYCLIC` allows neither.
- Adding to or subtracting from a large integer no longer fails with a timestamp range error.

## [2.2.0] - 2026-12-10

Cypher fixes and behavior that now matches Kùzu: `=~`, `uuid()`, column defaults, joins over shared primary keys and COPY of list columns. Three behavior changes affect `DELETE`, NULL ordering and write queries without `RETURN`. Review **Changed** before upgrading.

### Changed

Behavior changes that match Kùzu. Review them before upgrading:

- `DELETE` refuses a node that still has relationships, with an error that suggests `DETACH DELETE`. Previously it removed the relationships silently, as `DETACH DELETE` does.
- `NULL` sorts as the largest value: last in ascending order and first in descending order. Previously it sorted first ascending, which also changed which rows `SKIP` and `LIMIT` kept.
- A query that ends in a write clause such as `CREATE`, `SET`, `MERGE` or `DELETE`, with no `RETURN`, produces no rows. Previously it returned the matched or written rows.

### Fixed

- `=~` matches a regular expression against the whole string, as `regexp_full_match` does. Previously it returned its left operand, so `WHERE name =~ 'A.*'` failed with a type error.
- `uuid('…')` returns the UUID it is given. Previously it ignored its argument and returned a random UUID. `uuid()` with no argument still returns a random one.
- `SET n.p = NULL RETURN n.p` returns null. Previously that statement's own RETURN showed an empty string, although the stored value was null.
- `ORDER BY` an expression that is also returned, such as `RETURN label(n), count(*) ORDER BY label(n)`, sorts by that column. Previously the sort key was null after aggregation, so the rows came back unsorted.
- A node bound by an earlier clause keeps its table when a later pattern reaches it. When two node tables held the same key, `MATCH (z:A) WITH z MATCH (a)-[r]->(z)` also matched an edge ending at B's node with that key, so `DELETE r` could remove the wrong relationship.
- Undirected and incoming variable-length paths cross an edge between equal keys in different tables, such as A(1)→B(1), from either end. Previously only a same-table self-loop was meant to be skipped, but every equal-key edge was.
- Column defaults apply to rows created later by Cypher `CREATE`, by the create branch of `MERGE` and by the C# write API. Previously `CREATE` ignored defaults added with `ALTER TABLE`, and list defaults such as `DEFAULT [7, 8]` reached only the rows that existed at the time.
- `COPY` checks each list element against the declared element type and rejects invalid text, such as `invalid` in a `BOOL[]` or `nonsense` in a `DATE[]`. Previously `FALSE` was read as true and invalid dates were stored as text.
- `COPY` keeps whitespace inside quoted CSV strings, so `" abc "` and `abc` are different keys.
- In an unquoted CSV list cell, a quoted element may contain brackets and commas, such as `[']','x']`.
- `CSVReader.ReadAllRows(int)` is available again, so code compiled against 2.0 runs against 2.1 and later.
- `DeclaredTypeDescriptor` compares by value again, including its array dimensions.
- `version()` reports a prerelease package version, such as `2.1.0-rc.1`, when the build sets one with `/p:PackageVersion`.

## [2.1.0] - 2026-12-10

Fixed-size array types, and COPY support for quoted CSV fields and list columns.

### Added

- Fixed-size array types such as `FLOAT[3]` and `INT64[3][2]`, as in Kùzu. The last suffix is the outer level, so `INT64[3][2]` holds two lists of three values. `CREATE`, `SET`, `MERGE`, `COPY` and the C# write API reject a value of the wrong length. Arrays are stored and queried as lists, so list functions, vector functions and vector indexes accept them.
- `CAST` converts to list and array types, such as `CAST([1, 2] AS DOUBLE[])` or `CAST('[1,2,3]' AS FLOAT[3])`. A value of the wrong length gives null.
- `ALTER TABLE ... ADD` accepts a list literal as `DEFAULT`, such as `DEFAULT [0.5, 0.5]`.

### Fixed

- `COPY` from CSV honours quoted fields: commas, line breaks and doubled quotes inside quotes belong to the value. Previously every comma split a cell.
- `COPY` loads list columns from cells such as `[1.5,2.5]`, quoted or not, and checks their element types. Previously the raw text was stored, and reading the column failed.

## [2.0.0] - 2026-12-10

BogDB 2.0 tightens query semantics, makes schema changes and commits durable across crashes, and gives readers consistent snapshots while other connections write. Read **Breaking changes** and **Upgrade notes** before upgrading from 1.x.

### Breaking changes

- Graph algorithm IDs use catalog table IDs and detect stale row layouts. File-backed IDs include a layout token. Resolve the table and primary key again after reopening.
- DDL inside an explicit transaction now raises an error. Run table, sequence and index DDL as its own statement outside the transaction. Other work in the open transaction can still commit or roll back.
- Duplicate Cypher node and relationship table creation now fails unless `IF NOT EXISTS` is specified. Creating an FTS index on a missing property reports a query error.
- Missing fields in map and struct expressions now raise an error. A present field with a null value still returns null.
- In a `UNION` branch or correlated `CALL { ... }`, functions with undeclared columns require an explicit yield list such as `YIELD id, name`. Functions that declare their columns still support `YIELD *` there.
- `node_degree` and `k_hop_count` return null for an ID that names no visible node, instead of 0. This includes a `k_hop_count` cached before the node was deleted.
- A failed schema commit takes the open database handle out of service. Close it and reopen the database before continuing. Extension index definitions now commit atomically with the catalog. Existing FTS and vector definition files are read until the first change to that extension's indexes.
- A commit succeeds once its WAL record is flushed. If the checkpoint that follows fails, the commit still reports success and the checkpoint stays pending; later commits, `Checkpoint()` and close retry it. An explicit `Checkpoint()` still throws the storage error. Read `CheckpointStatus` to detect a checkpoint that keeps failing.
- Database-level catalog calls such as `BogDatabase.CreateIndex` no longer fail while another connection has a read transaction open. While another connection has a write in progress, including a short auto-commit write, they fail immediately with an error naming that cause. Retry once the write finishes.

### Added

- Look up graph algorithm node IDs by table and primary key with `GetGdsNodeId` and `GetGdsNodeKey`. Start an algorithm by key with the table/key overload of `RunGds` or paired Cypher arguments `source_table` and `source_key`.
- `BogDatabase.CheckpointStatus` reports whether a checkpoint is pending, the message from the last failed checkpoint and the time of the last successful one on this handle. A database reopened with committed WAL still to checkpoint starts as pending.
- `CREATE SEQUENCE` supports ascending and descending increments, bounds, cycling and `IF NOT EXISTS`. Declared sequences retain their definitions and current values on reopen and can be removed with `DROP SEQUENCE`.
- Procedure calls accept `YIELD *` in a query pipeline and `WHERE` after a yield list, including aliased columns.

### Changed

- HNSW keeps up to 2M diverse links per node on the bottom layer and prunes a list once it grows 25% past that. This restores recall on data without cluster structure, which fell when the bottom layer kept M links, and keeps the clustered-data improvement.
- HNSW selects diverse neighbors on the bottom layer to improve routing between vector clusters. Previously saved vector graphs rebuild from table rows on reopen.
- HNSW construction and search reuse their beam and visited-node storage. L2 and dot-product indexes use SIMD distance calculations during graph traversal. Updated indexes compact tombstoned vectors in the background while continuing to serve reads and writes.
- Vector queries in a read transaction search an immutable spatial index plus the embedding changes visible to that snapshot.
- Full-text search uses versioned postings and BM25 corpus statistics during ingest. Older readers can query the maintained index while newer writes commit.
- Queries and catalog reads wait for concurrent schema changes to commit. An already running query finishes against its bound schema.
- Concurrent scans, direct reads, graph algorithms, and full-text and vector searches use the reader’s transaction snapshot while another connection changes data.
- File-backed writes sync the graph log once per transaction before publishing its WAL commit marker. This reduces the cost of bulk inserts.
- Equality filters and inline patterns can seek a declared primary key. EXPLAIN identifies primary-key lookups for reads and writes.
- Opening a database appends checkpointed column values directly. Replaying a deletion trims the removed row’s version entries without scanning every row in the column.
- File-backed reads skip checkpointing. Writes checkpoint when the combined WAL and graph log reach 16 MiB, on explicit checkpoint, or on close. Configure the threshold with `WithCheckpointThresholdBytes`. Unlogged catalog changes still publish their required snapshot immediately. Repeated checkpoints reuse column overflow pages.
- Node deletion visits incident relationship rows through the adjacency indexes and resolves relationship table directions once per statement.
- Single-row writes avoid clearing populated columns before replacing them and avoid materializing every embedding in a chunk to refresh its statistics.

### Fixed

- Relationship patterns resolve each endpoint to a node table the relationship's schema connects. When two node tables held the same primary key, an endpoint without a label could resolve to the wrong table: `MATCH ()-[r:AB]->() RETURN count(r)` missed edges, and variable-length paths followed edges that belong to the other node. An undirected pattern such as `(b:B)-[:AB]-(x)` now finds neighbors on the source side of the schema. `label()` and `labels()` return a node's table name instead of null.
- Rolling back inserts invalidates graph algorithm node IDs only for the rows it released. IDs for other rows in the table keep resolving, and cached results such as `pagerank_score` stay readable through them.
- HNSW construction and search retain the closest beam candidates. Existing vector index files rebuild from table rows on open. Spatial index maintenance builds replacement trees outside transaction commits.
- Deleting a node removes its incident relationship rows. Relationships created in multi-connection tables retain both endpoint table identities across checkpoint and recovery.
- Graph algorithm calls bind positional options by algorithm. Weakly connected component IDs distinguish tables and agree in sequential and parallel runs. Omitted SERIAL primary keys are generated during CREATE, MERGE and COPY, and the counter survives reopen and recovery.
- Graph algorithms resolve relationship endpoints against visible node keys and preserve node offsets across deletions in the query snapshot.
- Graph algorithm scalar accessors and `clear_gds_cache()` now use the calling connection’s last run of each algorithm. Disposing the connection releases its results.
- Sequence definition conflicts are checked before committing the WAL. A conflict leaves the database open for a retry.
- `ALTER TABLE` changes are written to the WAL and recovered after a crash: table rename, property add, drop and rename, and relationship endpoint add and drop. Recovery keeps the declared type, such as `FLOAT[][]`, and the `DEFAULT` value, which is backfilled into existing rows. Previously an ALTER whose checkpoint failed was lost on restart.
- If the WAL flush fails at commit, the caller gets the error and the transaction's rows stay invisible to other connections. Previously other connections could see changes that would not survive a restart.
- A read transaction that started before an indexed row was deleted or changed now finds that row through the index, as it does by scan. This also holds when the index is created after the change.
- An index created while older readers are active now releases postings for deleted rows and superseded property values when those readers finish.
- `version()`, `db_version()` and `gds_version()` return the package version, such as `2.0.0`, instead of `0.9.0-ng`. `TableFunctions.BogDbNgVersion` is now a `static readonly` field instead of a constant.

### Upgrade notes

- This version can write a new WAL record type for `ALTER TABLE`, and its catalog and graph snapshots carry extra WAL positions. Versions up to 1.5.x ignore the snapshot additions but cannot replay the new WAL record. Before opening a database with an older version, call `Checkpoint()` with no transaction open, confirm it succeeds, and close the database. A successful checkpoint empties the WAL.
- Vector index files saved by 1.x are rebuilt from table rows the first time 2.0 opens the database. Large indexes add a one-time delay to that open.

## [1.5.0] - 2026-12-06

### Added
- **.NET 10 support.** Every BogDB package (core, extensions, and the `bogdb-mcp`,
  `bogdb-codegen-mcp` and `acop-mcp` tools) now ships both a `net9.0` and a `net10.0` build;
  NuGet picks the right one for the consuming project. The test suite runs on both.

### Changed

Behavior-affecting — review before upgrading:

- **Null follows Kùzu's three-valued logic.** A comparison with a null operand is null, not
  true or false: `null > 0`, `null <= 1`, `null = null` and `x <> 1` for a null `x` are all null.
  AND is false if either side is false, OR is true if either side is true, and otherwise a null
  side makes them null; XOR and NOT of null are null. A `WHERE` keeps a row only when its
  predicate is true, so:
  - `WHERE x <= 5` no longer returns rows where `x` is null (`null <= 5` was true), and
    `WHERE NOT x > 5`, `WHERE NOT x IN [...]` and `WHERE NOT name STARTS WITH 'A'` no longer
    return them either (NOT turned the unknown into true).
  - Arithmetic and math functions return null when an argument is null: `null * 10`,
    `round(null)` and `date + null` were 0, 0 and the date; `'a' + null` was `'a'`.
  - `null IN [1, 2]` is null (it was false).

  Queries that relied on null rows passing a negated or range filter should test
  `IS NULL` explicitly.
- **Subscripts and slices follow Kùzu.** `x[i]` is Kùzu's `LIST_EXTRACT` and `x[a..b]` its
  `LIST_SLICE`, so positions are 1-based, not 0-based as in Neo4j: `[10, 20, 30][1]` is `10` and
  `[10, 20, 30][-1]` is `30`. As in Kùzu:
  - `[10, 20, 30][0]` fails with "List extract takes 1-based position.", and `[10, 20, 30][4]`
    with "list_extract(list, index): index=4 is out of range.".
  - A subscript or slice of anything but a list or string, or with a non-integer position, fails
    with "Function LIST_EXTRACT (or LIST_SLICE) did not receive correct arguments". That includes
    maps: Kùzu has no `m['key']`; read a map with `m.key`.
  - A string subscript counts characters (grapheme clusters); 0 or past the end gives `''`.
  - A slice includes its end and clamps its bounds: `[1, 2, 3, 4][2..3]` is `[2, 3]`.
  - `IN`, subscripts and slices apply strictly left to right: `x IN list[2..3]` slices the
    result of `IN` and fails; write `x IN (list[2..3])`.

  Subscripts used to be ignored (see Fixed), so queries ported from Neo4j that index from 0
  should be checked.
- **`list_slice()` and `array_slice()` are Kùzu's `LIST_SLICE`**, the same function as
  `x[a..b]`. Negative bounds now count from the end (they were clamped to the start, so
  `list_slice([1, 2, 3, 4], -2, 4)` was the whole list and is now `[3, 4]`), a string is sliced by
  character, and a call without exactly a list or string and two integer bounds fails with
  Kùzu's "did not receive correct arguments" message (it returned null).
- **`size()` follows Kùzu.** It counts a list's elements and a map's entries, and a string's
  characters as grapheme clusters: `size('é')` is 1 even when `é` is written as `e` plus an
  accent, and `size('😀')` is 1 (both were 2). `size(null)` is null (it was 0).
- **`x.key` on a value that is not a map, node or relationship fails**, as in Kùzu; it returned
  null. `WITH 5 AS x RETURN x.key` fails with Kùzu's "x has data type INT64 but
  (NODE,REL,STRUCT,ANY) was expected.", and `struct_extract(5, 'key')` with its "Function
  STRUCT_EXTRACT did not receive correct arguments" message. (Kùzu raises both when binding; BogDB
  raises them when the value is read.) `null.key` is still null.
- **`list_extract()` and `list_element()` are Kùzu's `LIST_EXTRACT`**, the same function as
  `x[i]`, with the same errors. Position 0 used to return the first element and is now an error,
  and an out-of-range position used to return null and is now an error. A string now gives a
  character (it gave null), and anything else but a list fails. Queries that used 0 for the first
  element should use 1.
- **Cypher `CREATE` adds a relationship on every execution.** Repeating it for the same
  type and endpoints now produces parallel edges, each with its own properties. A traversal
  returns one match per edge, and `SET` or `DELETE` on a matched edge affects that edge alone.
  Use `MERGE` to reuse a relationship that matches the pattern.
- A write statement that fails during execution in an explicit transaction makes the
  transaction rollback-only. Use `ROLLBACK` to discard its writes before starting a new transaction.
- **Primary keys are enforced.** A node table's primary key is now unique and required:
  - `CREATE` with a key that already exists fails with "Found duplicated primary key value …"
    (the same error `MERGE` already raised). It used to overwrite the existing node's properties.
    A duplicate within one statement (`UNWIND [5, 5] AS k CREATE (:T {id: k})`) fails the whole
    statement, which writes nothing.
  - Tables keyed on a column other than `id` (e.g. `PRIMARY KEY(name)`) are now keyed on that
    column for `CREATE` and `MERGE`. They used to key each node on a random GUID, so duplicate
    names were accepted. `MERGE` now detects a conflicting key on any key column.
  - `CREATE`/`MERGE` without a value for the primary key fails ("primary key '…' must be given a
    value"). It used to store a GUID string in the key column, which later broke comparisons
    such as `WHERE i.id = 5`.
  - `SET` on a primary-key property is rejected ("… because it is used as primary key"), as in
    Kùzu. It changed the property but not the node's identity, and could create duplicates.
  - `COPY ... FROM` fails on a duplicate key, within the file or against existing rows, and
    loads nothing. It used to keep the last duplicate. `COPY` now runs in a write transaction so
    a failure rolls back the rows loaded before it. (Rows with an empty key are still skipped.)
  - Nodes created before this release in tables whose key is not named `id` keep their GUID
    keys, so duplicates of those older rows are not detected.
  - `BogConnection.UpsertNode` is unchanged: it still inserts or replaces, by design.
- **Sequences belong to one database.** `nextval`, `currval`, `setval` and `SHOW_SEQUENCES()`
  now use a store owned by each `BogDatabase`, instead of one store shared by every database in
  the process. Two databases open in the same process no longer advance or list each other's
  sequences. Sequences are still held in memory only, so they start empty each time a database
  is opened; before, they could carry over from an earlier database in the same process.
- The planner no longer evaluates sequence functions while planning a query, so a predicate
  such as `WHERE nextval('s') > 0` advances the counter only when it is evaluated.

Other changes:

- Samples now target .NET 10 only (EF Core samples move to EF Core 10).
- Extension probing under `bin/<Configuration>/` looks in the folder for the running runtime
  (e.g. `net10.0`) instead of always `net9.0`.

### Fixed
- **Graph algorithm CALLs in Cypher returned no rows.** `CALL pagerank() YIELD node, rank
  RETURN ...` (and wcc, k_hop, variable_length_path, sssp, delta_stepping and their aliases) ran
  mock computations on empty input and returned nothing; only the `CALL algo() YIELD *` shortcut
  reached the real algorithms. They now run, with named arguments such as `maxHops := 2`
  (`maxIterations`, `dampingFactor`, `source`, `weightProperty`, `direction`, `concurrency`) or
  the shortcut's positional order (source, max iterations, damping factor, weight property,
  direction). `page_rank` is accepted as Kùzu's name for `pagerank`.
- **Parallel graph algorithms could fail or miss paths**: threads read the graph's adjacency
  while another was still building it ("Collection was modified", or too few paths).
- An unknown function in `CALL` now fails with "function NAME does not exist." (as in Kùzu)
  instead of returning no rows.
- **Property access on a map returned null.** `row.src` on an `UNWIND`/`WITH` map, nested
  `row.a.b`, `$param.key` and `{a: 1}.a` all evaluated to null, so a bulk load written as
  `UNWIND $rows AS row MATCH (a:N {id: row.src}), (b:N {id: row.dst}) CREATE (a)-[:R]->(b)` matched
  nothing. As in Kùzu's `STRUCT_EXTRACT`, a key is matched ignoring case (an exact match wins);
  `struct_extract()` now does the same. A missing key is null (Kùzu rejects it when binding,
  against the map's type). Properties of nodes collected into a list
  (`WITH collect(p) AS ps UNWIND ps AS q RETURN q.name`) also read correctly now, and `m.name` no
  longer returns an unrelated variable that happens to be called `name`. A `WITH`/`UNWIND`
  variable is always read from its own value. When it reused the name of a node from earlier in
  the query, the property read that node instead: in
  `MATCH (n:P {id: 1}) WITH {id: 2} AS n MATCH (t:P {id: n.id}) SET t.name = 'x'`, `n.id` was 1
  and the wrong node was updated.
- **Subscripts and slices were ignored.** `list[2]`, `'text'[1]` and `list[2..3]` (or
  `list[2:3]`) returned the whole value. They now evaluate as in Kùzu; see "Subscripts and slices
  follow Kùzu" under Changed. A `UINT16` value can be a position or bound, and
  `CAST(x AS UINT16)` works (it returned null).
- **An aggregate inside an expression was evaluated row by row.** `RETURN size(collect(x))`,
  `count(*) + 1`, `collect(x)[1]` and `CASE WHEN ... THEN count(*) END` treated the aggregate as
  a per-row value, so `UNWIND [1, 2, 3] AS x RETURN size(collect(x))` returned one row per input
  instead of `3`, and over no input rows such an expression returned no rows instead of one
  (`... RETURN count(*) > 0` gave nothing). Aggregates are now computed first and the expression
  is evaluated from each group's results. A grouping key used again inside it reads the group's
  key: `RETURN r.d AS d, r.d + toString(count(*))` gives `'a2'`, and `RETURN x % 2, (x % 2) *
  100 + count(*)` uses each group's `x % 2`.
- **Expressions in one `RETURN`/`WITH` could read aliases defined beside them.** In
  `WITH {id: 2} AS m, m.id AS prior`, `prior` read the new `m` (2) instead of the incoming one.
  Every item now reads the clause's input.
- **Escaped names as map keys kept their backticks**: ``{`a b`: 1}`` had the key `` `a b` ``,
  so ``m.`a b` `` found nothing. As in Kùzu, only the outer backticks are removed (a doubled
  backtick inside stays doubled).
- **A function registered on the database under a built-in's name** (`list_contains`,
  `starts_with`, ...) was bypassed by index planning and constant folding, which used the
  built-in; queries could give different results with and without an index. Overridden names
  are now left to run time.
- **`size()` of a list returned the length of its text form**: `size([1, 2])` was 5. It now
  counts the elements; see "`size()` follows Kùzu" under Changed.
- **A constant condition next to an indexed equality could be dropped.** With an index on
  `p.name`, the planner folds `WHERE p.name = 'Ann' AND <constant>` and drops a constant that is
  true. It evaluated list and map literals and functions registered on the database
  (`ScalarFunctionRegistry`) as null, so conditions such as `size([1, 2]) <> 2` or
  `plus_one(1) <> 2` counted as true and were dropped. Literals are now built properly, and
  functions the planner does not know are left to run time.
- **MATCH patterns that read variables from earlier clauses returned wrong rows, and
  relationships created from them landed on the wrong nodes.** In
  `UNWIND [1, 2, 3] AS i MATCH (a:N {id: i}), (b:N {id: i + 1}) CREATE (a)-[:R]->(b)` every
  relationship was attached to the last row's nodes (3→4); a single-node pattern such as
  `UNWIND $ids AS i MATCH (a:N {id: i})` or `... MATCH (a:N) WHERE a.id = i` returned no rows;
  `MATCH (a) ... MATCH (b {id: a.id + 1})`, `OPTIONAL MATCH` and references between parts of one
  MATCH (`MATCH (a {id: 1}), (b {id: a.id + 1})`) were wrong the same way. The pattern was joined
  to the earlier clauses and evaluated once, independently of their rows. It is now evaluated
  per outer row (a new apply operator, shown as `APPLY` in `EXPLAIN`). Bulk loads written as
  `UNWIND ... MATCH ... CREATE` before this release should be checked for misplaced relationships.
- **`CREATE (a)-[:R]->(:N {...})` lost the relationship** when the new endpoint node had no
  variable name: the edge was stored against a random id instead of the created node. An
  endpoint that cannot be resolved now fails the statement instead of writing a dangling edge.
- **Every cross product leaked 10 MB of native memory**, allocated and never used or freed.
- A node pattern that gives the table's primary key (`(n:T {id: ...})`) looks the node up
  directly instead of scanning the table, falling back to a scan when the keyed lookup misses.
- **Expressions in a `RETURN` with no `MATCH`/`UNWIND` before it ran twice.** `RETURN f() AS v`
  evaluated `f()` once in the expressions scan and again in the projection, so side effects
  happened twice: each `RETURN nextval('s')` advanced the counter by 2. Each item now runs once.
- **`ORDER BY` on a `RETURN` alias re-evaluated the aliased expression** for every row. It now
  sorts on the value already projected, so `RETURN f() AS v ORDER BY v` runs `f()` once per row.
- **`RETURN DISTINCT ... AS v ORDER BY v` was rejected** when `v` aliased a computed expression
  (for example `x * 10`), with "all expressions in ORDER BY must appear in the projection".
- **A `WITH` with no `MATCH`/`UNWIND` before it was ignored.** `WITH 1 AS x RETURN x` returned
  null, its `WHERE`/`ORDER BY`/`LIMIT` did nothing, and functions in it were never called. It now
  projects over a single row, like a source-less `RETURN`. `WITH ... ORDER BY <alias>` also sorts
  on the projected value instead of evaluating the expression again.
- **Writes inside `CALL { ... }` subqueries were silently lost.** Three causes, all fixed:
  - A statement whose only writes were inside a `CALL` ran in a read-only transaction, so the
    writes were discarded. Write detection now looks inside `CALL` bodies, including nested ones.
  - A correlated subquery that imported a plain value (an `UNWIND` alias, a scalar) was rewritten
    into a query that failed to bind, and the failure was swallowed, so it returned no rows.
    Outer values are now imported as query parameters in front of the unchanged subquery text
    (node variables are still re-matched by primary key), so the subquery's own `WITH`, `WHERE`,
    `ORDER BY` and `LIMIT` apply as written, and text values are no longer quoted into the query.
  - A subquery that writes now runs once per outer row, as Cypher specifies, even without
    correlated variables. Read-only subqueries without correlation are still evaluated once.
- **A failing `CALL` subquery now fails the query** with "CALL subquery failed: ..." instead of
  quietly contributing no rows.
- **Aliases defined inside a `CALL` subquery no longer leak into, or reshape, the enclosing
  query's scope.** `... CALL { WITH x WITH x AS y ... RETURN y } RETURN y` no longer fails with
  "Variable y already exists in scope", and outer variables stay visible after the `CALL`.

### Security
- `BogDB.Extensions.SQLite` now depends on `Microsoft.Data.Sqlite` 10.0.15, which brings in
  SQLitePCLRaw 2.1.13 and its patched native SQLite (GHSA-2m69-gcr7-jv3q; 2.1.11 and earlier
  are affected). Consumers of the package get the fix without any change on their side.

## [1.4.1] - 2026-10-23

### Fixed
- **ACOP MCP claim renewal.** `acop_update_claim` with `action=renew` now sends
  `requestedTtlSeconds`, which CLAiR requires, so renewals no longer fail with a 400. The tool
  accepts `requested_ttl_seconds` (falling back to the legacy `renew_seconds`, default 300) and
  passes along the agent's `progress_summary` and an optional `expected_renewal_count`.

## [1.4.0] - 2026-07-24

Correctness, crash, and liveness hardening from an adversarial multi-agent review of the query
engine — index/scan and traversal/transaction semantics. Eighteen confirmed defects were fixed,
each covered by a regression test in `BogDb.Tests/Adversarial/AdversarialFindingTests.cs` (the
`F##` tags below are those tests).

### Changed

Behavior-affecting corrections — review before upgrading:

- **`UNWIND` after a reading clause now preserves cardinality.** `MATCH (p) UNWIND [1,2] AS k`
  emits one row per (matched row, list element) with `p` still bound, instead of dropping the
  MATCH and returning list-only rows with unbound variables. (F04)
- **`MERGE` with an all-null key is now rejected.** `MERGE (n {email: null})` — where every named
  property evaluates to null — raises an error instead of silently matching an arbitrary existing
  node. A pattern with at least one non-null key still stores the null ones as typed nulls, and a
  keyless `MERGE (n:Label)` still matches-any. (F05)
- **`min()` / `max()` return the argument's type.** Over an `INT64` column they return a long
  (previously a double), and they now work over `STRING` and temporal columns using the same
  ordering as `ORDER BY`. (F20, F24)
- **`GROUP BY` distinguishes values by type.** Keys that merely share a string form — e.g. integer
  `1` and string `'1'` — no longer collapse into one group; grouping now uses the same equality as
  `count(DISTINCT)`. Equal numbers across numeric types (`1` and `1.0`) and multiple nulls still
  group together. (F17)
- **Disposing a connection rolls back an open transaction.** A `BogConnection` disposed with an
  uncommitted write transaction (e.g. an exception escaping a `using` block) now rolls back and
  releases the single-writer slot, instead of leaving it held so every later write fails with
  "Only one write transaction". (F21)

### Fixed

- **Cypher `CREATE` on a file-backed database now persists.** Writes issued through Cypher `CREATE`
  were written only to the graph log and lost — invisible in the same session and after reopen — in
  every transaction mode. (F02)
- **`MATCH … CREATE` creates one row per matched row** instead of a single row regardless of match
  count; the same latch also capped relationship creation. (F01)
- **Secondary-index correctness** across maintenance, planning, and scanning:
  - `STARTS WITH` on an indexed property no longer returns rows whose value changed after a `SET`.
    (F06)
  - Re-`SET` / re-upsert of an indexed row no longer produces duplicate index-scan hits. (F07)
  - `WHERE p = 'a' AND p = 'c'` on an indexed property now returns the intersection (∅), not the
    union. (F08)
  - An indexed multi-label pattern `(:A|B {p: …})` no longer drops every label but the first. (F09)
  - Building an index after a delete no longer misnumbers postings, so indexed lookups don't miss
    live nodes. (F10)
  - `ROLLBACK` of a `DELETE` now restores the node's secondary-index entries. (F11)

  These fixes preserve the index's append-only MVCC design, so a reader whose snapshot predates an
  update still resolves the node through its former value.
- **`WITH <node>, <aggregate>` keeps the node variable in scope**, so a following
  `MATCH (node)-[…]->(…)` resolves it instead of matching nothing. (F03)
- **`MERGE` after a relationship-pattern `MATCH` on the same table** no longer throws "Collection
  was modified" (the adjacency rows are snapshotted before iteration). (F23)
- **`min` / `max` / `sum` / `avg` over a `STRING` or temporal column** no longer throw; min/max
  compute the value, and sum/avg raise a clear "requires numeric values" error. (F24)
- **Extreme, infinite, or NaN `DOUBLE` values** no longer crash `DISTINCT`, `MERGE`, or
  `count(DISTINCT)` — and, latently, `ORDER BY` — via `Convert.ToDecimal` overflow. (F25)

### Notes

- Catalog DDL was historically allowed in explicit transactions and survived rollback. Starting with 2.0.0, run DDL outside an explicit transaction.

## [1.3.3] - 2026-07-24

### Fixed
- Consolidated the graph log behind a single shared parser, so a new record type can no longer be
  taught to one reader and not another — the root cause behind the 1.3.2 recovery defect.
- Fixed live visibility of committed graph inserts.

## [1.3.2] - 2026-07-23

### Fixed
- Graph-log record type 5 (relationship `MERGE`) was rejected by the `GraphStore` recovery reader,
  aborting recovery for any log containing a MERGE'd edge.

## [1.3.1] - 2026-07-23

### Fixed
- Index-scan-driven `DELETE` skipped nodes (stale/duplicate secondary-index hits) because it
  iterated a live posting list while that list was being mutated.

## [1.3.0] - 2026-07-23

### Added
- Vector (HNSW) and full-text (FTS) index hardening: incremental maintenance on mutation, on-disk
  persistence of the index structures, and rebuild-or-restore on reopen.
- Per-hop predicate filtering in variable-length traversal —
  `MATCH (a)-[r:REL*lo..hi (rr, nn | WHERE …)]->(b)` — pruning edges during the traversal.

[Unreleased]: https://github.com/BeyondOrdinary/BogDB/compare/v2.4.0...HEAD
[2.4.0]: https://github.com/BeyondOrdinary/BogDB/compare/v2.3.2...v2.4.0
[2.3.2]: https://github.com/BeyondOrdinary/BogDB/compare/v2.3.1...v2.3.2
[2.3.1]: https://github.com/BeyondOrdinary/BogDB/compare/v2.3.0...v2.3.1
[2.3.0]: https://github.com/BeyondOrdinary/BogDB/compare/v2.2.0...v2.3.0
[2.2.0]: https://github.com/BeyondOrdinary/BogDB/compare/v2.1.0...v2.2.0
[2.1.0]: https://github.com/BeyondOrdinary/BogDB/compare/v2.0.0...v2.1.0
[2.0.0]: https://github.com/BeyondOrdinary/BogDB/compare/v1.5.0...v2.0.0
[1.5.0]: https://github.com/BeyondOrdinary/BogDB/compare/v1.4.1...v1.5.0
[1.4.1]: https://github.com/BeyondOrdinary/BogDB/compare/v1.4.0...v1.4.1
[1.4.0]: https://github.com/BeyondOrdinary/BogDB/compare/v1.3.3...v1.4.0
[1.3.3]: https://github.com/BeyondOrdinary/BogDB/compare/v1.3.2...v1.3.3
[1.3.2]: https://github.com/BeyondOrdinary/BogDB/compare/v1.3.1...v1.3.2
[1.3.1]: https://github.com/BeyondOrdinary/BogDB/compare/v1.3.0...v1.3.1
[1.3.0]: https://github.com/BeyondOrdinary/BogDB/releases/tag/v1.3.0
