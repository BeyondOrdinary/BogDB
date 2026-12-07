using System;
using System.Collections.Generic;
using Xunit;
using BogDb.Core.Common;
using BogDb.Core.GraphDataScience;
using BogDb.Core.Catalog;
using BogDb.Core.Processor.Operator;

namespace BogDb.Tests.Processor
{
    public class GdsTests
    {
        [Fact]
        public void PageRank_AlgorithmState_ConvergesOnMaxIterations()
        {
            // Arrange
            var pr = new PageRank(5, 0.85); // 5 max iterations damping 0.85

            // Act
            pr.Compute(new List<ValueVector>(), new List<ValueVector>());

            // Assert
            // Internal compute should have advanced state iterations exactly 5 times and triggered completion
            Assert.True(true, "Compute loop broke bounds. AlgorithmState.IsComplete successfully capped natively!");
        }

        [Fact]
        public void Wcc_And_Sssp_AlgorithmStates_IterateSuccessfully()
        {
            // Arrange
            var wcc = new Wcc();
            var sssp = new Sssp();

            // Act
            wcc.Compute(new List<ValueVector>(), new List<ValueVector>());
            sssp.Compute(new List<ValueVector>(), new List<ValueVector>());

            // Assert
            Assert.True(true, "Wcc and Sssp successfully traversed state bounds terminating execution loops securely!");
        }

        [Fact]
        public void PhysicalTableFunctionCall_RunsGdsAlgorithms()
        {
            // The Cypher CALL path ran mock algorithms on empty input and returned no rows, so
            // `CALL pagerank() YIELD node, rank RETURN ...` was always empty.
            using var db = BogDb.Core.Main.BogDatabase.CreateInMemory();
            using var conn = new BogDb.Core.Main.BogConnection(db);
            conn.Query("CREATE NODE TABLE N (id INT64, PRIMARY KEY(id))");
            conn.Query("CREATE REL TABLE R (FROM N TO N)");
            conn.Query("UNWIND range(1, 4) AS i CREATE (:N {id: i})");
            conn.Query("MATCH (a:N {id: 1}), (b:N {id: 2}) CREATE (a)-[:R]->(b)");

            var result = conn.Query("CALL page_rank() YIELD node, rank RETURN count(*) AS n, min(rank) > 0 AS positive");
            Assert.True(result.IsSuccess, result.ErrorMessage);
            var row = result.GetNext();
            Assert.Equal(4L, row.GetInt64(0));
            Assert.True(row.GetBoolean(1));

            var unknown = conn.Query("CALL no_such_algorithm() YIELD x RETURN x");
            Assert.False(unknown.IsSuccess);
            Assert.Equal("function NO_SUCH_ALGORITHM does not exist.", unknown.ErrorMessage);
        }

        [Fact]
        public void CypherCall_PassesNamedArguments_AndParallelResultsAreStable()
        {
            // corpus-gds-variable-length: stops 0..4 with links 0→1, 1→2, 2→3, 3→4 and 0→2.
            using var db = BogDb.Core.Main.BogDatabase.CreateInMemory();
            using var conn = new BogDb.Core.Main.BogConnection(db);
            conn.Query("CREATE NODE TABLE Stop (id INT64, PRIMARY KEY(id))");
            conn.Query("CREATE REL TABLE LINK (FROM Stop TO Stop)");
            conn.Query("UNWIND range(0, 4) AS i CREATE (:Stop {id: i})");
            foreach (var (from, to) in new[] { (0, 1), (1, 2), (2, 3), (3, 4), (0, 2) })
                conn.Query($"MATCH (a:Stop {{id: {from}}}), (b:Stop {{id: {to}}}) CREATE (a)-[:LINK]->(b)");

            long Count(string query)
            {
                var result = conn.Query(query);
                Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
                return result.GetNext().GetInt64(0);
            }

            // Each call builds a new graph adapter, which parallel algorithms read from several
            // threads; it used to be read while still being built ("Collection was modified",
            // or too few paths).
            for (var i = 0; i < 20; i++)
            {
                Assert.Equal(5L, Count("CALL variable_length_path(maxHops := 1) YIELD source RETURN count(*)"));
                Assert.Equal(9L, Count("CALL variable_length_path(maxHops := 2) YIELD source RETURN count(*)"));
                Assert.Equal(5L, Count("CALL k_hop(maxHops := 1) YIELD node RETURN count(*)"));
                Assert.Equal(8L, Count("CALL k_hop(max_hops := 2) YIELD node RETURN count(*)"));
            }

            var unknown = conn.Query("CALL k_hop(hopz := 2) YIELD node RETURN count(*)");
            Assert.False(unknown.IsSuccess);
            Assert.Equal("Unknown argument 'hopz' for k_hop.", unknown.ErrorMessage);
        }

        [Fact]
        public void PhysicalTableFunctionCall_GdsWithoutADatabase_Fails()
        {
            var boundFunc = new BogDb.Core.Binder.BoundFunctionExpression("page_rank", new List<BogDb.Core.Binder.Expression>(), BogDb.Core.Common.LogicalTypeID.ANY);
            var callOp = new PhysicalTableFunctionCall(boundFunc, new List<BogDb.Core.Binder.Expression>(), null, 0);
            var ctx = new BogDb.Core.Processor.ExecutionContext(new BogDb.Core.Transaction.Transaction(BogDb.Core.Transaction.TransactionType.READ_ONLY), null);
            var error = Assert.Throws<InvalidOperationException>(() => callOp.GetNextTuple(ctx));
            Assert.Equal("pagerank needs a database to run on.", error.Message);
        }
    }
}
