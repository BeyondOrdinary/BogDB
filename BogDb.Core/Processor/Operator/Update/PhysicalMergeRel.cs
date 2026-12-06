using System.Collections.Generic;
using BogDb.Core.Binder;

namespace BogDb.Core.Processor.Operator.Update;

public sealed class PhysicalMergeRel : PhysicalMergeGraph
{
    public PhysicalMergeRel(Main.BogDatabase database, QueryRel mergeRel,
        IReadOnlyList<BoundMergeAction> actions, PhysicalOperator? child, uint id)
        : base(database, SingleRelationship(mergeRel), actions, child, id, PhysicalOperatorType.MERGE_REL)
    {
    }

    private static QueryGraph SingleRelationship(QueryRel rel)
    {
        var graph = new QueryGraph();
        graph.AddQueryRel(rel);
        return graph;
    }
}
