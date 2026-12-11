using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Common;
using BogDb.Core.Extension;
using BogDb.Core.Function;
using BogDb.Core.Storage.Index;

namespace BogDb.Core.Planner;

/// <summary>
/// The Cypher Execution Planner.
/// Phase 8: Builds a real Scan → [Filter] → Projection logical plan from BoundRegularQuery.
/// </summary>
public sealed class Planner
{
    // GroupId records how a predicate combines with the others: predicates sharing a GroupId are UNIONed
    // (they came from one IN list or one OR-of-equalities), predicates with distinct GroupIds are
    // INTERSECTed (they are separate AND conjuncts). Grouping by property name instead — as the planner
    // once did — silently turned `p = 'a' AND p = 'c'` into `p = 'a' OR p = 'c'`, because two same-property
    // AND conjuncts look identical to two IN alternatives once flattened.
    private readonly record struct IndexLookupPredicate(string PropertyName, object LookupKey, bool IsPrefixScan = false, int GroupId = 0);
    private readonly Main.BogDatabase? _database;
    private int _markJoinCounter;

    public Planner(Main.BogDatabase? database = null)
    {
        _database = database;
    }

    public LogicalPlan GetBestPlan(BoundStatement boundStatement)
        => GetBestPlan(boundStatement, null);

    public LogicalPlan GetBestPlan(BoundStatement boundStatement, IReadOnlySet<string>? preBoundVariables)
    {
        return boundStatement.StatementType switch
        {
            StatementType.QUERY => PlanQuery(boundStatement, preBoundVariables),
            StatementType.COPY_TO => PlanCopyTo((BoundCopyTo)boundStatement),
            StatementType.COPY_FROM => PlanCopyFrom((BoundCopyFrom)boundStatement),
            StatementType.ATTACH_DATABASE => PlanAttachDatabase((BoundAttachDatabase)boundStatement),
            StatementType.EXTENSION => PlanExtensionStatement((BoundExtensionStatement)boundStatement),
            StatementType.CREATE_MACRO => PlanCreateMacro((BoundCreateMacro)boundStatement),
            StatementType.EXPLAIN => PlanExplain((BoundExplain)boundStatement, preBoundVariables),
            StatementType.STANDALONE_CALL => PlanStandaloneCall((BoundStandaloneCall)boundStatement),
            StatementType.STANDALONE_CALL_FUNCTION => PlanStandaloneCallFunction((BoundStandaloneCallFunction)boundStatement),
            _ => throw new NotSupportedException($"Planner does not support: {boundStatement.StatementType}")
        };
    }

    private LogicalPlan PlanExplain(BoundExplain boundStatement, IReadOnlySet<string>? preBoundVariables)
        => GetBestPlan(boundStatement.StatementToExplain, preBoundVariables);

    private static LogicalPlan PlanExtensionStatement(BoundExtensionStatement boundStatement)
    {
        var plan = new LogicalPlan
        {
            LastOperator = new Operator.LogicalExtensionStatement(boundStatement.Statement),
            Cost = 1
        };
        return plan;
    }

    private static LogicalPlan PlanAttachDatabase(BoundAttachDatabase boundStatement)
    {
        var plan = new LogicalPlan
        {
            LastOperator = new Operator.LogicalAttachDatabase(boundStatement),
            Cost = 1
        };
        return plan;
    }

    private static LogicalPlan PlanCreateMacro(BoundCreateMacro boundStatement)
    {
        var plan = new LogicalPlan
        {
            LastOperator = new Operator.LogicalCreateMacro(
                boundStatement.Name,
                boundStatement.Parameters,
                boundStatement.BodyExpression),
            Cost = 1
        };
        return plan;
    }

    // ─── COPY FROM ─────────────────────────────────────────────────────────────

    private static LogicalPlan PlanCopyFrom(BoundCopyFrom boundStatement)
    {
        var plan = new LogicalPlan
        {
            LastOperator = new Operator.LogicalCopyFrom(
                boundStatement.TableName,
                boundStatement.FilePath,
                boundStatement.ColumnOrder),
            Cost = 10
        };
        return plan;
    }

    private LogicalPlan PlanCopyTo(BoundCopyTo boundStatement)
    {
        var childPlan = PlanRegularQuery(boundStatement.Query, null);
        var plan = new LogicalPlan
        {
            LastOperator = new Operator.LogicalCopyTo(boundStatement.FilePath, boundStatement.ColumnNames, childPlan.LastOperator),
            Cost = 10
        };
        return plan;
    }

    // ─── STANDALONE CALL ───────────────────────────────────────────────────────

    private static LogicalPlan PlanStandaloneCallFunction(BoundStandaloneCallFunction boundStatement)
    {
        var op = new Operator.LogicalTableFunctionCall(boundStatement.FunctionExpression, Array.Empty<Expression>(), null);
        return new LogicalPlan { LastOperator = op, Cost = 10 };
    }

    private static LogicalPlan PlanStandaloneCall(BoundStandaloneCall boundStatement)
    {
        var op = new Operator.LogicalStandaloneCall(boundStatement.OptionName, boundStatement.OptionValue);
        return new LogicalPlan { LastOperator = op, Cost = 10 };
    }

    // ─── QUERY ─────────────────────────────────────────────────────────────────

    private LogicalPlan PlanQuery(BoundStatement boundStatement, IReadOnlySet<string>? preBoundVariables)
    {
        // If the caller is passing a real BoundRegularQuery, use the full pipeline.
        // For legacy/mock callers (e.g. PlannerTests MockBoundStatement), fall back to
        // a minimal Scan → Projection plan so existing tests continue to pass.
        if (boundStatement is BoundRegularQuery regularQuery)
            return PlanRegularQuery(regularQuery, preBoundVariables);

        // Minimal fallback plan for legacy tests
        var fallbackScan = new Operator.LogicalScanNodeProperty(
            new NodeExpression("n"), string.Empty, new List<PropertyExpression>());
        var fallbackProjection = new Operator.LogicalProjection(
            new List<BoundProjectionItem>(), fallbackScan);
        return new LogicalPlan { LastOperator = fallbackProjection, Cost = 100 };
    }

    private LogicalPlan PlanRegularQuery(BoundRegularQuery query, IReadOnlySet<string>? preBoundVariables)
    {
        var current = PlanSingleQuery(query.GetSingleQuery(0), preBoundVariables);

        for (var i = 1; i < query.GetNumSingleQueries(); i++)
        {
            var next = PlanSingleQuery(query.GetSingleQuery(i), preBoundVariables);
            var leftColumns = query.GetSingleQuery(0).ReturnClause?.Items;
            var rightColumns = query.GetSingleQuery(i).ReturnClause?.Items;
            if ((leftColumns == null) != (rightColumns == null))
                throw new InvalidOperationException("UNION branches must return the same number of columns.");
            if (leftColumns != null && rightColumns != null &&
                !leftColumns.Concat(rightColumns).Any(item => DynamicYieldExpression.IsSlot(item.ColumnName)) &&
                leftColumns.Count != rightColumns.Count)
                throw new InvalidOperationException("UNION branches must return the same number of columns.");
            current = new Operator.LogicalUnionAll(current, next)
            {
                LeftColumns = leftColumns,
                RightColumns = rightColumns
            };
            if (!query.GetIsUnionAll(i - 1))
            {
                current = new Operator.LogicalDistinct(current);
            }
        }

        if (query.GetIsProfile())
        {
            current = new Operator.LogicalProfile(current);
        }

        return new LogicalPlan
        {
            LastOperator = current,
            Cost = 100
        };
    }

    private Operator.LogicalOperator PlanSingleQuery(
        NormalizedSingleQuery singleQuery,
        IReadOnlySet<string>? preBoundVariables)
    {
        Operator.LogicalOperator? current = null;
        var currentVars = preBoundVariables == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(preBoundVariables, StringComparer.Ordinal);
        bool pendingWrites = false;
        Expression? combinedWhere = null;

        void ApplyPendingFilter()
        {
            if (combinedWhere == null || current == null) return;
            current = LowerExistsToMarkJoin(combinedWhere, current, currentVars, out combinedWhere);
            if (combinedWhere != null)
                current = new Operator.LogicalFilter(combinedWhere, current);
            combinedWhere = null;
        }

        foreach (var clause in singleQuery.Clauses)
        {
            if (clause is BoundUpdatingClause update)
            {
                ApplyPendingFilter();
                current = BufferCorrelatedReads(current);
                current = PlanUpdatingClause(update, current);
                pendingWrites = true;
                continue;
            }

            if (clause is BoundMatchClause matchClause)
            {
                if (matchClause.ClauseType == BogDb.Core.Parser.ClauseType.OPTIONAL_MATCH)
                {
                    if (combinedWhere != null && current != null)
                    {
                        current = new Operator.LogicalFilter(combinedWhere, current);
                        combinedWhere = null;
                    }

                    var optionalPlan = BuildMatchClausePlan(matchClause, preBoundVariables);
                    var left = current ?? new Operator.LogicalSingleRow();
                    current = current != null && ReadsOuterVariables(matchClause)
                        ? new Operator.LogicalApply(left, optionalPlan, currentVars, CollectVariables(matchClause.QueryGraph), optional: true)
                        : BuildOptionalJoinBetween(left, optionalPlan, currentVars, CollectVariables(matchClause.QueryGraph));
                    currentVars.UnionWith(CollectVariables(matchClause.QueryGraph));
                    continue;
                }

                if (current != null && ReadsOuterVariables(matchClause))
                {
                    // The pattern reads variables bound by earlier clauses: evaluate it per row.
                    ApplyPendingFilter();
                    current = new Operator.LogicalApply(current!, BuildMatchClausePlan(matchClause, preBoundVariables), currentVars, CollectVariables(matchClause.QueryGraph), optional: false);
                    currentVars.UnionWith(CollectVariables(matchClause.QueryGraph));
                    continue;
                }

                if (TryBuildWhereBackedIndexPlan(matchClause, preBoundVariables, out var indexPlan, out var residualWhere))
                {
                    Operator.LogicalOperator matchPlan = residualWhere != null
                        ? new Operator.LogicalFilter(residualWhere, indexPlan)
                        : indexPlan;
                    var matchVars = CollectVariables(matchClause.QueryGraph);
                    if (current == null)
                    {
                        current = matchPlan;
                        currentVars = matchVars;
                    }
                    else
                    {
                        current = BuildJoinBetween(current, matchPlan, currentVars, matchVars);
                        currentVars.UnionWith(matchVars);
                    }
                    continue;
                }

                if (matchClause.QueryGraph.GetNumPatternParts() == 0)
                {
                    var fallbackPlan = BuildLegacyQueryGraphPlan(matchClause.QueryGraph);
                    var fallbackVars = CollectVariables(matchClause.QueryGraph);
                    if (current == null)
                    {
                        current = fallbackPlan;
                        currentVars = fallbackVars;
                    }
                    else
                    {
                        current = BuildJoinBetween(current, fallbackPlan, currentVars, fallbackVars);
                        currentVars.UnionWith(fallbackVars);
                    }
                }
                else
                {
                    var matchPlan = BuildPatternPartGraphPlan(
                        matchClause.QueryGraph,
                        preBoundVariables,
                        matchClause.WherePredicate,
                        out var matchWhere);

                    var matchVars = CollectVariables(matchClause.QueryGraph);
                    if (current == null)
                    {
                        current = matchPlan;
                        currentVars = matchVars;
                    }
                    else
                    {
                        current = BuildJoinBetween(current, matchPlan, currentVars, matchVars);
                        currentVars.UnionWith(matchVars);
                    }

                    if (matchWhere != null)
                        combinedWhere = combinedWhere == null
                            ? matchWhere
                            : new BoundBooleanExpression(ExpressionType.AND, combinedWhere, matchWhere);
                    continue;
                }

                // Collect WHERE predicates
                if (matchClause.WherePredicate != null)
                    combinedWhere = combinedWhere == null
                        ? matchClause.WherePredicate
                        : new BoundBooleanExpression(ExpressionType.AND, combinedWhere, matchClause.WherePredicate);
            }
            else if (clause is BoundWithClause withClause)
            {
                ApplyPendingFilter();
                current ??= CreateOneRowSource(withClause.ProjectionBody.ProjectionItems);
                if (pendingWrites)
                {
                    current = BufferWrites(current);
                    pendingWrites = false;
                }

                current = PlanProjectionBody(withClause.ProjectionBody, current);
                currentVars = withClause.ProjectionBody.ProjectionItems
                    .Select(item => item.ColumnName)
                    .ToHashSet(StringComparer.Ordinal);
                if (withClause.WherePredicate != null)
                {
                    // WHERE after WITH acts as a new filter natively
                    current = new Operator.LogicalFilter(withClause.WherePredicate, current);
                }
            }
            else if (clause is BoundInQueryCall inQueryCall)
            {
                ApplyPendingFilter();
                foreach (var variable in inQueryCall.OutVariables.OfType<VariableExpression>())
                    currentVars.Add(variable.HasAlias() ? variable.GetAlias() : variable.VariableName);
                var tfc = new Operator.LogicalTableFunctionCall(inQueryCall.BoundFunctionExpression, inQueryCall.OutVariables, current);
                current = tfc;

                if (inQueryCall.WherePredicate != null)
                {
                    current = new Operator.LogicalFilter(inQueryCall.WherePredicate, current);
                }
            }
            else if (clause is BoundUnwindClause unwindClause)
            {
                // UNWIND — creates a LogicalUnwind that iterates the collection and exposes each element via alias
                current = new Operator.LogicalUnwind(unwindClause.Expression, unwindClause.Alias, current);
                currentVars.Add(unwindClause.Alias);
            }
            else if (clause is BoundCallSubquery callSubquery)
            {
                ApplyPendingFilter();
                if (pendingWrites && current != null)
                    current = BufferWrites(current);
                pendingWrites = callSubquery.BoundInnerQuery.HasUpdates();
                if (pendingWrites)
                    current = BufferCorrelatedReads(current);

                // CALL { subquery } — plan the inner query and wrap it
                var innerPlanner = new Planner(_database);
                var innerPlan = innerPlanner.GetBestPlan(callSubquery.BoundInnerQuery);

                var logicalCallSub = new Operator.LogicalCallSubquery(
                    callSubquery.BoundInnerQuery,
                    callSubquery.CorrelatedVariables,
                    callSubquery.CorrelatedVarInfos,
                    callSubquery.OutputColumnNames,
                    callSubquery.InnerQueryText,
                    current);
                logicalCallSub.InnerPlan = innerPlan;
                current = logicalCallSub;

                // Register output column names as active variables
                foreach (var colName in callSubquery.OutputColumnNames)
                {
                    if (!currentVars.Contains(colName))
                        currentVars.Add(colName);
                }
            }
        }

        ApplyPendingFilter();
        if (singleQuery.ReturnClause is { } ret)
        {
            current ??= CreateOneRowSource(ret.Items);
            if (pendingWrites && ret.ProjectionBody.LimitExpression != null)
                current = BufferWrites(current);
            current = PlanProjectionBody(ret.ProjectionBody, current);
        }

        return current ?? new Operator.LogicalScanNodeProperty(new NodeExpression("empty"), "", new List<PropertyExpression>());
    }

    // Finish correlated reads before downstream writes can change their remaining matches.
    private static Operator.LogicalOperator? BufferCorrelatedReads(Operator.LogicalOperator? input)
        => input != null && HasStreamingApply(input)
            ? new Operator.LogicalAccumulate(AccumulateType.REGULAR, Array.Empty<Expression>(), null, input)
            : input;

    private static bool HasStreamingApply(Operator.LogicalOperator op)
        => op is Operator.LogicalApply || (op is not Operator.LogicalAccumulate && op.Children.Any(HasStreamingApply));

    private static Operator.LogicalAccumulate BufferWrites(Operator.LogicalOperator writes)
        => new(AccumulateType.WRITE, Array.Empty<Expression>(), null, writes);

    private static Operator.LogicalOperator PlanProjectionBody(
        BoundProjectionBody body, Operator.LogicalOperator current)
    {
        var items = body.ProjectionItems;
        if (items.Count > 0)
        {
            current = PlanProjectionItems(items, current);
            if (body.IsDistinct)
                current = new Operator.LogicalDistinct(current);
        }
        if (body.OrderByElements.Count > 0)
        {
            current = new Operator.LogicalOrderBy(
                body.OrderByElements.Select(e => e.Expression).ToList(),
                body.OrderByElements.Select(e => e.IsAscending).ToList(), current);
        }
        if (body.SkipExpression != null)
            current = new Operator.LogicalSkip(body.SkipExpression, current);
        if (body.LimitExpression != null)
            current = new Operator.LogicalLimit(body.LimitExpression, current);
        return current;
    }

    private static Operator.LogicalOperator PlanProjectionItems(
        IReadOnlyList<BoundProjectionItem> items, Operator.LogicalOperator input)
    {
        var keys = items.Where(item => !item.Expression.ContainsAggregate).ToList();
        if (keys.Count == items.Count)
            return new Operator.LogicalProjection(items.ToList(), input);
        var aggregates = items.Except(keys).ToList();
        if (aggregates.All(item => item.Expression is BoundFunctionExpression { IsAggregate: true }))
            return new Operator.LogicalAggregate(items, keys, aggregates, input);

        // Evaluate grouping keys and aggregate calls first. The final projection reads their
        // result slots, so wrapping collect() in a scalar expression still aggregates all rows.
        var slots = new List<BoundProjectionItem>(keys);
        // Match keys by structure: a key repeated inside an aggregate expression (r.d in
        // `r.d + toString(count(*))`) is a separately bound copy, and must read the key's slot.
        // Matched by identity, it was evaluated after grouping, where r is unbound, as null.
        var keyColumns = new Dictionary<Expression, ProjectedColumnExpression>(StructuralExpressionComparer.Instance);
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            keyColumns.TryAdd(key.Expression, new ProjectedColumnExpression(key.ColumnName, key.Expression.DataType, i));
        }
        var output = new List<BoundProjectionItem>(items.Count);
        foreach (var item in items)
        {
            var expression = ProjectAggregateResult(item.Expression, slots, keyColumns);
            output.Add(new BoundProjectionItem(expression, item.ColumnName));
        }

        var aggregate = new Operator.LogicalAggregate(slots, keys, slots.Skip(keys.Count).ToList(), input);
        return new Operator.LogicalProjection(output, aggregate);
    }

    private static Expression ProjectAggregateResult(Expression expression, List<BoundProjectionItem> slots,
        IReadOnlyDictionary<Expression, ProjectedColumnExpression> keyColumns)
    {
        if (keyColumns.TryGetValue(expression, out var column))
            return column;

        Expression Lift(Expression child) => ProjectAggregateResult(child, slots, keyColumns);
        switch (expression)
        {
            case BoundFunctionExpression { IsAggregate: true } aggregate:
                var index = slots.Count;
                slots.Add(new BoundProjectionItem(aggregate, string.Empty));
                return new ProjectedColumnExpression(string.Empty, aggregate.DataType, index);
            case BoundFunctionExpression function:
                return new BoundFunctionExpression(function.FunctionName, function.Arguments.Select(Lift).ToList(), function.DataType)
                {
                    IsDistinct = function.IsDistinct,
                    FieldReceiver = function.FieldReceiver
                };
            case BoundComparisonExpression comparison:
                return new BoundComparisonExpression(comparison.ExpressionType, Lift(comparison.Left), Lift(comparison.Right));
            case BoundBooleanExpression boolean:
                return boolean.Right == null
                    ? new BoundBooleanExpression(boolean.ExpressionType, Lift(boolean.Left))
                    : new BoundBooleanExpression(boolean.ExpressionType, Lift(boolean.Left), Lift(boolean.Right));
            case BoundLambdaExpression lambda:
                return new BoundLambdaExpression(lambda.ParameterNames, Lift(lambda.Body));
            case BoundQuantifierExpression quantifier:
                return new BoundQuantifierExpression(quantifier.QuantifierName, quantifier.VariableName,
                    Lift(quantifier.CollectionExpression), Lift(quantifier.PredicateExpression));
            default:
                return expression;
        }
    }

    private Operator.LogicalOperator BuildPatternPartPlan(
        QueryPatternPart part,
        IReadOnlySet<string>? preBoundVariables)
    {
        if (part.GetNumNodes() == 0)
        {
            throw new InvalidOperationException("Pattern part must contain at least one node.");
        }

        var firstNode = part.GetNode(0);
        var isCorrelatedRoot = !string.IsNullOrEmpty(firstNode.VariableName) &&
            preBoundVariables != null &&
            preBoundVariables.Contains(firstNode.VariableName);

        Operator.LogicalOperator current = isCorrelatedRoot
            ? new Operator.LogicalSingleRow()
            : CreateRootNodeAccessOperator(firstNode);

        return BuildPatternPartPlan(part, current);
    }

    private static Operator.LogicalOperator BuildPatternPartPlan(
        QueryPatternPart part,
        Operator.LogicalOperator rootOperator)
    {
        Operator.LogicalOperator current = rootOperator;

        for (var relIdx = 0; relIdx < part.GetNumRels(); relIdx++)
        {
            var rel = part.GetRel(relIdx);
            bool isRecursive = rel.LowerBound != "1" || rel.UpperBound != "1";

            if (isRecursive)
            {
                int lb = int.TryParse(rel.LowerBound, out var l) ? l : 1;
                int ub = string.IsNullOrEmpty(rel.UpperBound) ? int.MaxValue : (int.TryParse(rel.UpperBound, out var u) ? u : 1);
                current = new Operator.LogicalRecursiveExtend(rel, lb, ub, current);
            }
            else
            {
                current = new Operator.LogicalTraverseRel(rel, current);
            }
        }

        return current;
    }

    private static Operator.LogicalOperator BuildPatternPartPlanFromRoot(
        QueryPatternPart part,
        int rootNodeIndex,
        Operator.LogicalOperator rootOperator)
    {
        Operator.LogicalOperator current = rootOperator;

        for (var relIdx = rootNodeIndex - 1; relIdx >= 0; relIdx--)
        {
            current = AppendRelTraversal(current, ReverseQueryRel(part.GetRel(relIdx)));
        }

        for (var relIdx = rootNodeIndex; relIdx < part.GetNumRels(); relIdx++)
        {
            current = AppendRelTraversal(current, part.GetRel(relIdx));
        }

        return current;
    }

    private static Operator.LogicalOperator AppendRelTraversal(
        Operator.LogicalOperator current,
        QueryRel rel)
    {
        bool isRecursive = rel.LowerBound != "1" || rel.UpperBound != "1";
        if (isRecursive)
        {
            int lb = int.TryParse(rel.LowerBound, out var l) ? l : 1;
            int ub = string.IsNullOrEmpty(rel.UpperBound) ? int.MaxValue : (int.TryParse(rel.UpperBound, out var u) ? u : 1);
            return new Operator.LogicalRecursiveExtend(rel, lb, ub, current);
        }

        return new Operator.LogicalTraverseRel(rel, current);
    }

    private Operator.LogicalOperator BuildLegacyQueryGraphPlan(QueryGraph graph)
    {
        if (graph.GetNumQueryRels() == 1 && graph.GetNumQueryNodes() > 0)
        {
            var rel = graph.GetQueryRel(0);
            var root = CreateRootNodeAccessOperator(rel.SrcNode);
            return new Operator.LogicalTraverseRel(rel, root);
        }

        Operator.LogicalOperator? current = null;
        for (int j = 0; j < graph.GetNumQueryNodes(); j++)
        {
            var queryNode = graph.GetQueryNode(j);
            var scanNode = CreateRootNodeAccessOperator(queryNode);

            current = current == null ? scanNode : new Operator.LogicalNestedLoopJoin(current, scanNode);
        }

        return current ?? new Operator.LogicalScanNodeProperty(new NodeExpression("empty"), "", new List<PropertyExpression>());
    }

    private static bool TryBuildGraphPlanFromRoot(
        QueryGraph graph,
        QueryNode rootNode,
        Operator.LogicalOperator rootOperator,
        out Operator.LogicalOperator plan,
        out int cycleValidationCount)
    {
        plan = rootOperator;
        cycleValidationCount = 0;

        var boundNodes = new HashSet<QueryNode> { rootNode };
        var remainingRels = new List<QueryRel>(graph.GetQueryRels());

        while (remainingRels.Count > 0)
        {
            var progressed = false;
            for (var relIdx = 0; relIdx < remainingRels.Count; relIdx++)
            {
                var rel = remainingRels[relIdx];
                var srcBound = boundNodes.Contains(rel.SrcNode);
                var dstBound = boundNodes.Contains(rel.DstNode);

                if (!srcBound && !dstBound)
                    continue;

                if (srcBound && dstBound)
                {
                    var validationBranch = AppendRelTraversal(new Operator.LogicalSingleRow(), rel);
                    plan = BuildJoinBetween(
                        plan,
                        validationBranch,
                        CollectVariablesFromBoundNodes(boundNodes),
                        CollectVariables(rel));
                    cycleValidationCount++;
                }
                else
                {
                    plan = srcBound
                        ? AppendRelTraversal(plan, rel)
                        : AppendRelTraversal(plan, ReverseQueryRel(rel));
                    boundNodes.Add(rel.SrcNode);
                    boundNodes.Add(rel.DstNode);
                }
                remainingRels.RemoveAt(relIdx);
                progressed = true;
                break;
            }

            if (!progressed)
                return false;
        }

        foreach (var node in graph.GetQueryNodes())
        {
            if (!boundNodes.Contains(node))
                return false;
        }

        return true;
    }

    private static HashSet<string> CollectVariables(QueryRel rel)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(rel.VariableName))
            variables.Add(rel.VariableName);
        if (!string.IsNullOrEmpty(rel.SrcNode.VariableName))
            variables.Add(rel.SrcNode.VariableName);
        if (!string.IsNullOrEmpty(rel.DstNode.VariableName))
            variables.Add(rel.DstNode.VariableName);
        return variables;
    }

    private static HashSet<string> CollectVariablesFromBoundNodes(IEnumerable<QueryNode> nodes)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!string.IsNullOrEmpty(node.VariableName))
                variables.Add(node.VariableName);
        }

        return variables;
    }

    private static Operator.LogicalOperator BuildIndexLookupPlan(
        string tableName,
        string variableName,
        IReadOnlyList<IndexLookupPredicate> predicates)
    {
        if (predicates.Count == 0)
            throw new InvalidOperationException("Indexed lookup plan requires at least one predicate.");

        // Group predicates by GroupId. Members of a group came from ONE source that means UNION — an IN
        // list, or an OR of equalities on the same property. Distinct groups are separate AND conjuncts
        // and must INTERSECT (via ValueJoin), whether or not they share a property. Grouping by property
        // instead unioned `p = 'a' AND p = 'c'` into `p = 'a' OR p = 'c'`. Preserve first-seen group order
        // so plan shape stays deterministic.
        var groupOrder = new List<int>();
        var groupedByGroup = new Dictionary<int, List<IndexLookupPredicate>>();
        foreach (var pred in predicates)
        {
            if (!groupedByGroup.TryGetValue(pred.GroupId, out var list))
            {
                list = new List<IndexLookupPredicate>();
                groupedByGroup[pred.GroupId] = list;
                groupOrder.Add(pred.GroupId);
            }
            list.Add(pred);
        }

        Operator.LogicalOperator? plan = null;
        foreach (var groupId in groupOrder)
        {
            var groupPredicates = groupedByGroup[groupId];

            // Build UNION of scans within the group (IN / OR-of-equalities semantics)
            Operator.LogicalOperator current = new LogicalIndexScanNode(
                tableName,
                groupPredicates[0].PropertyName,
                groupPredicates[0].LookupKey,
                variableName,
                groupPredicates[0].IsPrefixScan);

            for (var i = 1; i < groupPredicates.Count; i++)
            {
                var nextScan = new LogicalIndexScanNode(
                    tableName,
                    groupPredicates[i].PropertyName,
                    groupPredicates[i].LookupKey,
                    variableName,
                    groupPredicates[i].IsPrefixScan);
                current = new Operator.LogicalUnionAll(current, nextScan);
            }

            // Intersect across groups (AND conjuncts)
            plan = plan == null
                ? current
                : new Operator.LogicalValueJoin(plan, current, new[] { variableName });
        }

        return plan!;
    }

    private static Operator.LogicalOperator BuildExternalIndexLookupPlan(
        string tableName,
        string variableName,
        ExternalIndexLookup predicate)
        => new LogicalExternalIndexScanNode(predicate, variableName);

    private long EstimatePredicateFanout(string tableName, IndexLookupPredicate predicate)
    {
        if (!predicate.IsPrefixScan && _database?.NodeTables.TryGetValue(tableName, out var primaryTable) == true &&
            primaryTable.IsStoragePrimaryKey(predicate.PropertyName)) return 1;
        if (_database == null ||
            predicate.LookupKey is Binder.Expression ||
            !_database.NodeIndexes.TryGetValue(tableName, out var tableIndexes))
        {
            return long.MaxValue / 4;
        }

        if (predicate.IsPrefixScan)
        {
            var prefix = predicate.LookupKey is string s ? s : predicate.LookupKey?.ToString() ?? "";
            return tableIndexes.TryLookupByPrefix(predicate.PropertyName, prefix, out var prefixOffsets)
                ? prefixOffsets.Count
                : long.MaxValue / 4;
        }

        return tableIndexes.TryLookupAll(predicate.PropertyName, predicate.LookupKey, out var nodeOffsets)
            ? nodeOffsets.Count
            : long.MaxValue / 4;
    }

    private List<IndexLookupPredicate> OrderPredicatesByEstimatedFanout(
        string tableName,
        IReadOnlyList<IndexLookupPredicate> predicates)
    {
        return predicates
            .OrderBy(predicate => EstimatePredicateFanout(tableName, predicate))
            .ThenBy(predicate => predicate.PropertyName, StringComparer.Ordinal)
            .ToList();
    }

    private long EstimatePredicatesFanout(
        string tableName,
        IReadOnlyList<IndexLookupPredicate> predicates)
    {
        if (predicates.Count == 0)
            return long.MaxValue / 4;

        long best = long.MaxValue / 4;
        foreach (var predicate in predicates)
            best = Math.Min(best, EstimatePredicateFanout(tableName, predicate));
        return best;
    }

    private bool TryApplyAdditionalNodeIndexFilters(
        IReadOnlyList<QueryNode> nodes,
        string rootVariable,
        IReadOnlySet<string>? preBoundVariables,
        HashSet<string> planVariables,
        ref Operator.LogicalOperator plan,
        ref Expression? residualWhere,
        out int additionalIndexFilterCount,
        out long additionalFanoutPenalty)
    {
        additionalIndexFilterCount = 0;
        additionalFanoutPenalty = 0;

        if (_database == null || residualWhere == null)
            return false;

        var usedVariables = new HashSet<string>(StringComparer.Ordinal) { rootVariable };

        while (true)
        {
            QueryNode? bestNode = null;
            List<IndexLookupPredicate>? bestPredicates = null;
            Expression? bestResidual = null;
            long bestFanout = long.MaxValue / 4;

            foreach (var node in nodes)
            {
                if (string.IsNullOrEmpty(node.VariableName) ||
                    usedVariables.Contains(node.VariableName) ||
                    !planVariables.Contains(node.VariableName) ||
                    !IsEligibleWhereIndexedRootNode(node, preBoundVariables))
                {
                    continue;
                }

                if (!TryExtractIndexablePredicates(node, node.TableNames[0], residualWhere, out var predicates, out var candidateResidual))
                    continue;

                var candidateFanout = EstimatePredicatesFanout(node.TableNames[0], predicates);
                if (bestNode == null || candidateFanout < bestFanout)
                {
                    bestNode = node;
                    bestPredicates = predicates;
                    bestResidual = candidateResidual;
                    bestFanout = candidateFanout;
                }
            }

            if (bestNode == null || bestPredicates == null)
                break;

            var orderedPredicates = OrderPredicatesByEstimatedFanout(bestNode.TableNames[0], bestPredicates);
            var lookupPlan = BuildIndexLookupPlan(bestNode.TableNames[0], bestNode.VariableName, orderedPredicates);
            plan = BuildJoinBetween(
                plan,
                lookupPlan,
                planVariables,
                new HashSet<string>(StringComparer.Ordinal) { bestNode.VariableName });
            residualWhere = bestResidual;
            usedVariables.Add(bestNode.VariableName);
            additionalIndexFilterCount++;
            additionalFanoutPenalty += bestFanout;
        }

        return additionalIndexFilterCount > 0;
    }

    private static Operator.LogicalOperator BuildJoinBetween(
        Operator.LogicalOperator left,
        Operator.LogicalOperator right,
        HashSet<string> leftVars,
        HashSet<string> rightVars)
    {
        var shared = new List<string>();
        foreach (var variable in rightVars)
        {
            if (leftVars.Contains(variable))
            {
                shared.Add(variable);
            }
        }

        return shared.Count > 0
            ? new Operator.LogicalValueJoin(left, right, shared)
            : new Operator.LogicalNestedLoopJoin(left, right) { DisjointScopes = true };
    }

    private static Operator.LogicalOperator BuildOptionalJoinBetween(
        Operator.LogicalOperator left,
        Operator.LogicalOperator right,
        HashSet<string> leftVars,
        HashSet<string> rightVars)
    {
        var shared = new List<string>();
        foreach (var variable in rightVars)
        {
            if (leftVars.Contains(variable))
                shared.Add(variable);
        }

        return new Operator.LogicalOptionalJoin(left, right, shared);
    }

    /// <summary>
    /// True when a MATCH pattern's inline properties or WHERE read variables bound by earlier
    /// clauses: UNWIND/WITH aliases, or nodes and relationships from an earlier MATCH. Such a
    /// pattern must be evaluated once per outer row (<see cref="Operator.LogicalApply"/>). A join
    /// evaluates it once, independently of the outer rows, so those references read whichever
    /// row happened to be bound (or none).
    /// </summary>
    private static bool ReadsOuterVariables(BoundMatchClause match)
    {
        var own = CollectVariables(match.QueryGraph);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in match.QueryGraph.GetPatternParts())
            referenced.UnionWith(ReferencedVariables(part));
        if (match.WherePredicate != null)
            CollectReferencedVariables(match.WherePredicate, referenced, locals: null);

        referenced.ExceptWith(own);
        return referenced.Count > 0;
    }

    /// <summary>Variables read by a pattern part's inline properties, other than its own.</summary>
    private static HashSet<string> ReferencedVariables(QueryPatternPart part)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in part.GetNodes())
        {
            foreach (var (_, value) in node.InlineProperties)
                CollectReferencedVariables(value, referenced, locals: null);
            if (node.InlinePropertyBag != null)
                CollectReferencedVariables(node.InlinePropertyBag, referenced, locals: null);
        }
        foreach (var rel in part.GetRels())
        {
            foreach (var (_, value) in rel.InlineProperties)
                CollectReferencedVariables(value, referenced, locals: null);
            if (rel.InlinePropertyBag != null)
                CollectReferencedVariables(rel.InlinePropertyBag, referenced, locals: null);
            if (rel.PerHopPredicate != null)
            {
                var locals = new HashSet<string>(StringComparer.Ordinal);
                if (rel.PerHopRelVariable != null) locals.Add(rel.PerHopRelVariable);
                if (rel.PerHopNodeVariable != null) locals.Add(rel.PerHopNodeVariable);
                CollectReferencedVariables(rel.PerHopPredicate, referenced, locals);
            }
        }
        referenced.ExceptWith(CollectVariables(part));
        return referenced;
    }

    /// <summary>
    /// Collects the variables an expression reads. Names bound inside it (lambda parameters,
    /// quantifier variables) are excluded. Subquery imports also make the enclosing MATCH correlated.
    /// </summary>
    internal static void CollectReferencedVariables(Expression expression, HashSet<string> names, HashSet<string>? locals)
    {
        void Add(string? name)
        {
            if (!string.IsNullOrEmpty(name) && locals?.Contains(name) != true)
                names.Add(name);
        }

        switch (expression)
        {
            case BoundSubqueryExpression subquery:
                foreach (var name in CollectExpressionVariableReferences(subquery.BoundQuery, includePatternVariables: true))
                    if (subquery.OuterScope.Contains(name))
                        Add(name);
                break;
            case ProjectedColumnExpression:
                break; // ORDER BY reads the projection slot.
            case VariableExpression variable:
                Add(variable.VariableName);
                break;
            case NodeExpression node:
                Add(node.VariableName);
                break;
            case PropertyExpression property:
                Add(property.NodeVariableName);
                break;
            case BoundBooleanExpression boolean:
                CollectReferencedVariables(boolean.Left, names, locals);
                if (boolean.Right != null)
                    CollectReferencedVariables(boolean.Right, names, locals);
                break;
            case BoundComparisonExpression comparison:
                CollectReferencedVariables(comparison.Left, names, locals);
                CollectReferencedVariables(comparison.Right, names, locals);
                break;
            case BoundFunctionExpression function:
                foreach (var argument in function.Arguments)
                    CollectReferencedVariables(argument, names, locals);
                break;
            case BoundLambdaExpression lambda:
            {
                var inner = locals == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(locals, StringComparer.Ordinal);
                inner.UnionWith(lambda.ParameterNames);
                CollectReferencedVariables(lambda.Body, names, inner);
                break;
            }
            case BoundQuantifierExpression quantifier:
            {
                CollectReferencedVariables(quantifier.CollectionExpression, names, locals);
                var inner = locals == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(locals, StringComparer.Ordinal);
                inner.Add(quantifier.VariableName);
                CollectReferencedVariables(quantifier.PredicateExpression, names, inner);
                break;
            }
        }
    }

    private Operator.LogicalOperator BuildMatchClausePlan(
        BoundMatchClause matchClause,
        IReadOnlySet<string>? preBoundVariables)
    {
        if (TryBuildWhereBackedIndexPlan(matchClause, preBoundVariables, out var indexedPlan, out var residualWhere))
        {
            if (residualWhere != null)
                indexedPlan = new Operator.LogicalFilter(residualWhere, indexedPlan);
            return indexedPlan;
        }

        Operator.LogicalOperator? current = null;
        var currentVars = new HashSet<string>(StringComparer.Ordinal);

        if (matchClause.QueryGraph.GetNumPatternParts() == 0)
        {
            current = BuildLegacyQueryGraphPlan(matchClause.QueryGraph);
        }
        else
        {
            current = BuildPatternPartGraphPlan(
                matchClause.QueryGraph,
                preBoundVariables,
                matchClause.WherePredicate,
                out var remainingWhere);

            if (remainingWhere != null && current != null)
                current = new Operator.LogicalFilter(remainingWhere, current);
        }

        if (matchClause.QueryGraph.GetNumPatternParts() == 0 &&
            matchClause.WherePredicate != null &&
            current != null)
        {
            current = new Operator.LogicalFilter(matchClause.WherePredicate, current);
        }

        return current ?? new Operator.LogicalSingleRow();
    }

    private Operator.LogicalOperator BuildPatternPartGraphPlan(
        QueryGraph graph,
        IReadOnlySet<string>? preBoundVariables,
        Expression? wherePredicate,
        out Expression? residualWhere)
    {
        residualWhere = wherePredicate;

        var remainingParts = new List<QueryPatternPart>(graph.GetPatternParts());
        Operator.LogicalOperator? current = null;
        var currentVars = new HashSet<string>(StringComparer.Ordinal);

        // Inline properties may read another part of the same MATCH, e.g.
        // MATCH (a {id: 1}), (b {id: a.id + 1}). Such a part is planned after the parts it reads,
        // and evaluated per row of them (apply) instead of being joined independently.
        var partVariables = graph.GetPatternParts().SelectMany(CollectVariables).ToHashSet(StringComparer.Ordinal);
        bool IsReady(QueryPatternPart part)
        {
            foreach (var name in ReferencedVariables(part))
            {
                if (partVariables.Contains(name) && !currentVars.Contains(name))
                    return false;
            }
            return true;
        }

        while (remainingParts.Count > 0)
        {
            var anyReady = remainingParts.Any(IsReady);
            var selectedPartIndex = anyReady ? remainingParts.FindIndex(IsReady) : 0;
            Operator.LogicalOperator? selectedPlan = null;
            Expression? selectedResidualWhere = residualWhere;
            var selectedScore = IndexCandidateScore.Worst;
            var planningRootVariables = BuildPlanningRootVariables(preBoundVariables, currentVars);

            if (residualWhere != null)
            {
                for (var idx = 0; idx < remainingParts.Count; idx++)
                {
                    if (anyReady && !IsReady(remainingParts[idx]))
                        continue;
                    if (TryBuildWhereBackedPatternPartPlan(
                        remainingParts[idx],
                        residualWhere,
                        planningRootVariables,
                        out var indexedPartPlan,
                        out var updatedResidualWhere,
                        out var candidateRootIndex))
                    {
                        var candidateNode = remainingParts[idx].GetNode(candidateRootIndex);
                        var hasIndexPredicates = TryExtractIndexablePredicates(
                            candidateNode,
                            candidateNode.TableNames[0],
                            residualWhere!,
                            out var candidatePredicates,
                            out _);
                        var hasExternalIndexPredicate = !hasIndexPredicates && TryExtractExternalIndexPredicate(
                            candidateNode,
                            candidateNode.TableNames[0],
                            residualWhere!,
                            out _,
                            out _);
                        var predicateCount = hasIndexPredicates ? candidatePredicates.Count : hasExternalIndexPredicate ? 1 : 0;
                        var candidateFanout = hasIndexPredicates ? EstimatePredicatesFanout(candidateNode.TableNames[0], candidatePredicates) : 0;
                        var candidateScore = new IndexCandidateScore(
                            ScoreResidualPredicate(updatedResidualWhere),
                            -predicateCount,
                            candidateFanout,
                            remainingParts[idx].GetNumRels() - (current == null ? 0 : CountSharedVariables(currentVars, remainingParts[idx])),
                            0,
                            GetAnchorPenalty(candidateRootIndex, remainingParts[idx].GetNumNodes()),
                            idx);
                        if (selectedPlan == null || candidateScore.CompareTo(selectedScore) < 0)
                        {
                            selectedPartIndex = idx;
                            selectedPlan = indexedPartPlan;
                            selectedResidualWhere = updatedResidualWhere;
                            selectedScore = candidateScore;
                        }
                    }
                }
            }

            var selectedPart = remainingParts[selectedPartIndex];
            remainingParts.RemoveAt(selectedPartIndex);

            planningRootVariables = BuildPlanningRootVariables(preBoundVariables, currentVars);
            var partPlan = selectedPlan ?? BuildPatternPartPlan(selectedPart, planningRootVariables);
            if (selectedPlan != null)
                residualWhere = selectedResidualWhere;

            var partVars = CollectVariables(selectedPart);
            if (current == null)
            {
                current = partPlan;
                currentVars = partVars;
            }
            else
            {
                current = ReferencedVariables(selectedPart).Overlaps(currentVars)
                    ? new Operator.LogicalApply(current, partPlan, currentVars, partVars, optional: false)
                    : BuildJoinBetween(current, partPlan, currentVars, partVars);
                currentVars.UnionWith(partVars);
            }
        }

        return current ?? new Operator.LogicalSingleRow();
    }

    private static int CountSharedVariables(HashSet<string> currentVars, QueryPatternPart part)
    {
        if (currentVars.Count == 0)
            return 0;

        var shared = 0;
        foreach (var variable in CollectVariables(part))
        {
            if (currentVars.Contains(variable))
                shared++;
        }

        return shared;
    }

    private static IReadOnlySet<string>? BuildPlanningRootVariables(
        IReadOnlySet<string>? preBoundVariables,
        HashSet<string> currentVars)
    {
        if ((preBoundVariables == null || preBoundVariables.Count == 0) && currentVars.Count == 0)
            return null;

        var variables = preBoundVariables == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(preBoundVariables, StringComparer.Ordinal);
        variables.UnionWith(currentVars);
        return variables;
    }

    private static HashSet<string> CollectVariables(QueryPatternPart part)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        if (part.HasPathVariableName())
            variables.Add(part.GetPathVariableName());
        foreach (var node in part.GetNodes())
        {
            if (!string.IsNullOrEmpty(node.VariableName))
            {
                variables.Add(node.VariableName);
            }
        }
        foreach (var rel in part.GetRels())
        {
            if (!string.IsNullOrEmpty(rel.VariableName))
            {
                variables.Add(rel.VariableName);
            }
        }
        return variables;
    }

    private static HashSet<string> CollectVariables(QueryGraph graph)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in graph.GetPatternParts())
            if (part.HasPathVariableName())
                variables.Add(part.GetPathVariableName());
        foreach (var node in graph.GetQueryNodes())
        {
            if (!string.IsNullOrEmpty(node.VariableName))
            {
                variables.Add(node.VariableName);
            }
        }
        foreach (var rel in graph.GetQueryRels())
        {
            if (!string.IsNullOrEmpty(rel.VariableName))
            {
                variables.Add(rel.VariableName);
            }
        }
        return variables;
    }

    // ─── EXISTS / NOT EXISTS → MarkJoin lowering ───────────────────────────

    /// <summary>
    /// Scans the WHERE predicate for top-level AND-conjuncts that are EXISTS or
    /// NOT EXISTS subquery expressions and rewrites each into a LogicalMarkJoin.
    /// Returns the (potentially modified) plan and emits any remaining non-subquery
    /// predicate conjuncts through <paramref name="residualWhere"/>.
    /// </summary>
    private Operator.LogicalOperator LowerExistsToMarkJoin(
        Expression where,
        Operator.LogicalOperator current,
        HashSet<string> currentVars,
        out Expression? residualWhere)
    {
        // Decompose into top-level AND conjuncts
        var conjuncts = new List<Expression>();
        DecomposeAndConjuncts(where, conjuncts);

        var remaining = new List<Expression>();

        foreach (var conjunct in conjuncts)
        {
            if (TryExtractExistsSubquery(conjunct, out var subqueryExpr, out var isNegated))
            {
                // Plan the subquery independently (no preBoundVariables)
                // so the build side produces a full scan that can be hash-indexed.
                var subqueryPlan = PlanRegularQuery(subqueryExpr!.BoundQuery, null);
                var subqueryVars = CollectLogicalPlanVariables(subqueryPlan.LastOperator);

                // Safety check: the subquery must not reference outer variables
                // that it doesn't produce itself. This happens with raw pattern atoms
                // like WHERE (a)-[:R]->(b) which are lowered to EXISTS subqueries
                // with renamed inner variables and equality correlation predicates
                // (e.g. WHERE __g015_b = b). In those cases, the inner WHERE
                // references outer variable 'b' which can't be resolved independently.
                var referencedVars = CollectExpressionVariableReferences(subqueryExpr.BoundQuery);
                bool hasOuterOnlyRefs = false;
                foreach (var refVar in referencedVars)
                {
                    if (!subqueryVars.Contains(refVar) && currentVars.Contains(refVar))
                    {
                        hasOuterOnlyRefs = true;
                        break;
                    }
                }

                if (hasOuterOnlyRefs)
                {
                    // Can't run independently — keep as correlated subquery
                    remaining.Add(conjunct);
                    continue;
                }

                // Shared variables = intersection of outer plan vars and subquery vars
                var shared = new List<string>();
                foreach (var v in currentVars)
                {
                    if (subqueryVars.Contains(v))
                        shared.Add(v);
                }

                // Generate a unique mark variable name
                var markVar = $"__mark_{_markJoinCounter++}";

                // Create the mark join: probe = outer plan, build = subquery plan
                current = new Operator.LogicalMarkJoin(
                    current,
                    subqueryPlan.LastOperator,
                    shared,
                    markVar);

                // Replace the EXISTS expression with a filter on the mark variable.
                // For EXISTS:      WHERE __mark_0       (mark must be true)
                // For NOT EXISTS:  WHERE NOT __mark_0   (mark must be false)
                Expression markExpr = new VariableExpression(markVar, Common.LogicalTypeID.BOOL);
                if (isNegated)
                    markExpr = new BoundBooleanExpression(ExpressionType.NOT, markExpr);

                remaining.Add(markExpr);
            }
            else
            {
                remaining.Add(conjunct);
            }
        }

        // Rebuild the residual WHERE from remaining conjuncts
        residualWhere = null;
        foreach (var r in remaining)
        {
            residualWhere = residualWhere == null
                ? r
                : new BoundBooleanExpression(ExpressionType.AND, residualWhere, r);
        }

        return current;
    }

    /// <summary>
    /// Tries to extract a BoundSubqueryExpression(EXISTS) from a conjunct.
    /// Handles direct EXISTS and NOT(EXISTS) wrappers.
    /// </summary>
    private static bool TryExtractExistsSubquery(
        Expression conjunct,
        out BoundSubqueryExpression? subquery,
        out bool isNegated)
    {
        subquery = null;
        isNegated = false;

        // Direct EXISTS { ... }
        if (conjunct is BoundSubqueryExpression direct &&
            direct.SubqueryType == Parser.SubqueryType.EXISTS)
        {
            subquery = direct;
            return true;
        }

        // NOT EXISTS { ... }
        if (conjunct is BoundBooleanExpression boolExpr &&
            boolExpr.ExpressionType == ExpressionType.NOT &&
            boolExpr.Left is BoundSubqueryExpression inner &&
            inner.SubqueryType == Parser.SubqueryType.EXISTS)
        {
            subquery = inner;
            isNegated = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Decomposes an expression into top-level AND conjuncts.
    /// (a AND b AND c) → [a, b, c]
    /// </summary>
    private static void DecomposeAndConjuncts(Expression expr, List<Expression> result)
    {
        if (expr is BoundBooleanExpression boolExpr &&
            boolExpr.ExpressionType == ExpressionType.AND)
        {
            DecomposeAndConjuncts(boolExpr.Left, result);
            if (boolExpr.Right != null)
                DecomposeAndConjuncts(boolExpr.Right, result);
        }
        else
        {
            result.Add(expr);
        }
    }

    /// <summary>
    /// Recursively collects all variable names produced by a logical plan tree.
    /// Walks scan nodes, traversals, and unwind operators to find variable names.
    /// </summary>
    private static HashSet<string> CollectLogicalPlanVariables(Operator.LogicalOperator op)
    {
        var variables = new HashSet<string>(StringComparer.Ordinal);
        CollectLogicalPlanVariablesRecursive(op, variables);
        return variables;
    }

    private static void CollectLogicalPlanVariablesRecursive(
        Operator.LogicalOperator op,
        HashSet<string> variables)
    {
        switch (op)
        {
            case Operator.LogicalApply apply:
                CollectLogicalPlanVariablesRecursive(apply.Inner, variables);
                break;
            case Operator.LogicalScanNodeProperty scan:
                if (!string.IsNullOrEmpty(scan.Node.VariableName))
                    variables.Add(scan.Node.VariableName);
                break;

            case Operator.LogicalTraverseRel traverse:
                if (!string.IsNullOrEmpty(traverse.QueryRel.VariableName))
                    variables.Add(traverse.QueryRel.VariableName);
                if (!string.IsNullOrEmpty(traverse.QueryRel.SrcNode.VariableName))
                    variables.Add(traverse.QueryRel.SrcNode.VariableName);
                if (!string.IsNullOrEmpty(traverse.QueryRel.DstNode.VariableName))
                    variables.Add(traverse.QueryRel.DstNode.VariableName);
                break;

            case Operator.LogicalRecursiveExtend recursive:
                if (!string.IsNullOrEmpty(recursive.QueryRel.VariableName))
                    variables.Add(recursive.QueryRel.VariableName);
                if (!string.IsNullOrEmpty(recursive.QueryRel.SrcNode.VariableName))
                    variables.Add(recursive.QueryRel.SrcNode.VariableName);
                if (!string.IsNullOrEmpty(recursive.QueryRel.DstNode.VariableName))
                    variables.Add(recursive.QueryRel.DstNode.VariableName);
                break;

            case Operator.LogicalUnwind unwind:
                if (!string.IsNullOrEmpty(unwind.Alias))
                    variables.Add(unwind.Alias);
                break;

            case LogicalIndexScanNode indexScan:
                if (!string.IsNullOrEmpty(indexScan.VariableName))
                    variables.Add(indexScan.VariableName);
                break;
        }

        // Recurse into children
        for (int i = 0; i < op.GetNumChildren(); i++)
            CollectLogicalPlanVariablesRecursive(op.GetChild(i), variables);
    }

    /// <summary>
    /// Collects all variable names referenced in expressions within a BoundRegularQuery.
    /// This includes WHERE predicates in reading clauses, which may reference
    /// outer-scope variables via correlated references.
    /// </summary>
    private static HashSet<string> CollectExpressionVariableReferences(BoundRegularQuery query, bool includePatternVariables = false)
    {
        var vars = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < query.GetNumSingleQueries(); i++)
        {
            var sq = query.GetSingleQuery(i);
            foreach (var clause in sq.Clauses)
            {
                if (clause is BoundMatchClause matchClause)
                {
                    if (includePatternVariables)
                        vars.UnionWith(CollectVariables(matchClause.QueryGraph));
                    foreach (var part in matchClause.QueryGraph.GetPatternParts())
                        vars.UnionWith(ReferencedVariables(part));
                    if (matchClause.WherePredicate != null)
                        CollectReferencedVariables(matchClause.WherePredicate, vars, locals: null);
                }
            }
        }
        return vars;
    }

    private static Operator.LogicalOperator PlanUpdatingClause(BoundUpdatingClause clause, Operator.LogicalOperator? current)
    {
        switch (clause)
        {
            case BoundCreateClause create:
                return PlanCreateClause(create, current);
            case BoundMergeClause merge:
                return PlanMergeClause(merge, current);
            case BoundSetClause setClause:
                return PlanSetClause(setClause, current);
            case BoundDeleteClause delClause:
                return PlanDeleteClause(delClause, current);
            default:
                // Preserve pipeline stability for forward-compatible/unknown clause types.
                // Binder currently emits CREATE/MERGE/SET/DELETE only, so this path should
                // be rare and indicates an extension point rather than a fatal planner crash.
                return current ?? new Operator.LogicalScanNodeProperty(
                    new NodeExpression("empty"), "", new List<PropertyExpression>());
        }
    }

    private static Operator.LogicalOperator PlanCreateClause(BoundCreateClause create, Operator.LogicalOperator? current)
    {
        var insert = current != null 
            ? new Operator.LogicalInsert(create.CreateNodes, create.CreateRels, current)
            : new Operator.LogicalInsert(create.CreateNodes, create.CreateRels);
        return insert;
    }

    private static Operator.LogicalOperator PlanMergeClause(BoundMergeClause merge, Operator.LogicalOperator? current)
    {
        if (merge.QueryGraph.GetNumQueryNodes() == 1 && merge.QueryGraph.GetNumQueryRels() == 0)
        {
            var mergeNode = merge.QueryGraph.GetQueryNode(0);
            return current != null
                ? new Operator.LogicalMergeNode(mergeNode, merge.Actions, current)
                : new Operator.LogicalMergeNode(mergeNode, merge.Actions);
        }

        if (merge.QueryGraph.GetNumQueryNodes() == 2 && merge.QueryGraph.GetNumQueryRels() == 1)
        {
            var mergeRel = merge.QueryGraph.GetQueryRel(0);
            return current != null
                ? new Operator.LogicalMergeRel(mergeRel, merge.Actions, current)
                : new Operator.LogicalMergeRel(mergeRel, merge.Actions);
        }

        if (merge.QueryGraph.GetNumQueryNodes() > 0)
        {
            return current != null
                ? new Operator.LogicalMergeGraph(merge.QueryGraph, merge.Actions, current)
                : new Operator.LogicalMergeGraph(merge.QueryGraph, merge.Actions);
        }

        // Keep the remaining MERGE surface explicit: the currently supported paths all need at
        // least one bound query node in the graph.
        throw new NotSupportedException(
            "MERGE currently requires at least one query node and supports single-node, single-relationship, and broader connected graph patterns.");
    }

    private static Operator.LogicalOperator PlanSetClause(BoundSetClause setClause, Operator.LogicalOperator? current)
    {
        if (current == null) throw new InvalidOperationException("SET clause requires a preceding logical plan branch.");
        
        var relVars = CollectRelVariables(current);
        foreach (var item in setClause.SetItems)
        {
            bool targetsRel = item is BoundComparisonExpression comp && (
                comp.Left is PropertyExpression prop && (prop.OwnerIsRelationship ?? relVars.Contains(prop.NodeVariableName)) ||
                comp.Left is VariableExpression variable &&
                    (variable.QueryRel != null || relVars.Contains(variable.VariableName)));
            current = targetsRel
                ? new Operator.LogicalSetRelProperty([item], current)
                : new Operator.LogicalSetNodeProperty([item], current);
        }
        return current;
    }

    private static Operator.LogicalOperator PlanDeleteClause(BoundDeleteClause delClause, Operator.LogicalOperator? current)
    {
        if (current == null) throw new InvalidOperationException("DELETE clause requires a preceding logical plan branch.");
        
        var relVars = CollectRelVariables(current);
        var targetsRel = delClause.DeleteExpressions.Any(expr =>
            expr.DataType == LogicalTypeID.REL ||
            (expr is VariableExpression varExpr && relVars.Contains(varExpr.VariableName)));

        return targetsRel
            ? new Operator.LogicalDeleteRel(delClause.DeleteExpressions, current)
            : new Operator.LogicalDeleteNode(delClause.DeleteExpressions, current, delClause.IsDetach);
    }

    private static HashSet<string> CollectRelVariables(Operator.LogicalOperator root)
    {
        var relVars = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<Operator.LogicalOperator>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            switch (current)
            {
                case Operator.LogicalApply apply:
                    stack.Push(apply.Inner);
                    break;
                case Operator.LogicalTraverseRel traverseRel:
                    if (!string.IsNullOrEmpty(traverseRel.QueryRel.VariableName))
                        relVars.Add(traverseRel.QueryRel.VariableName);
                    break;
                case Operator.LogicalRecursiveExtend recursiveExtend:
                    if (!string.IsNullOrEmpty(recursiveExtend.QueryRel.VariableName))
                        relVars.Add(recursiveExtend.QueryRel.VariableName);
                    break;
                case Operator.LogicalInsert insert:
                    foreach (var rel in insert.CreateRels)
                        relVars.Add(rel.VariableName);
                    break;
                case Operator.LogicalMergeGraph graph:
                    foreach (var rel in graph.MergeGraph.GetQueryRels())
                        relVars.Add(rel.VariableName);
                    break;
                case Operator.LogicalMergeRel mergeRel:
                    if (!string.IsNullOrEmpty(mergeRel.MergeRel.VariableName))
                        relVars.Add(mergeRel.MergeRel.VariableName);
                    break;
            }

            for (int i = 0; i < current.GetNumChildren(); i++)
                stack.Push(current.GetChild(i));
        }

        return relVars;
    }

    private Operator.LogicalOperator CreateRootNodeAccessOperator(QueryNode queryNode)
    {
        if (TryCreateInlineIndexBackedNodePlan(queryNode, out var indexScan))
            return indexScan;

        // Multi-label node scan: emit a UnionAll of scan operators, one per label.
        // Example: MATCH (n:Person|Company) → UnionAll(Scan(Person), Scan(Company))
        if (queryNode.TableNames.Count > 1)
        {
            Operator.LogicalOperator current = new Operator.LogicalScanNodeProperty(
                new NodeExpression(queryNode.VariableName),
                queryNode.TableNames[0],
                queryNode.PropertyExpressions,
                queryNode.InlineProperties,
                queryNode.InlinePropertyBag);

            for (var labelIdx = 1; labelIdx < queryNode.TableNames.Count; labelIdx++)
            {
                var nextScan = new Operator.LogicalScanNodeProperty(
                    new NodeExpression(queryNode.VariableName),
                    queryNode.TableNames[labelIdx],
                    queryNode.PropertyExpressions,
                    queryNode.InlineProperties,
                    queryNode.InlinePropertyBag);
                current = new Operator.LogicalUnionAll(current, nextScan);
            }
            return current;
        }

        return new Operator.LogicalScanNodeProperty(
            new NodeExpression(queryNode.VariableName),
            queryNode.TableNames.Count > 0 ? queryNode.TableNames[0] : "",
            queryNode.PropertyExpressions,
            queryNode.InlineProperties,
            queryNode.InlinePropertyBag);
    }

    private bool TryCreateInlineIndexBackedNodePlan(QueryNode queryNode, out Operator.LogicalOperator indexScan)
    {
        indexScan = null!;

        if (_database == null ||
            string.IsNullOrEmpty(queryNode.VariableName) ||
            queryNode.TableNames.Count != 1 ||   // a multi-label (:A|B) pattern cannot be answered by a
            queryNode.InlinePropertyBag != null ||  // single-table index scan without dropping the other
            queryNode.InlineProperties.Count == 0)  // labels' rows; fall back to a scan that honors all.
        {
            return false;
        }

        var tableName = queryNode.TableNames[0];
        if (_database.NodeTables.TryGetValue(tableName, out var table) &&
            queryNode.InlineProperties.Any(p => table.IsStoragePrimaryKey(p.Key)) &&
            queryNode.InlineProperties.Any(p => !IsPrimaryKeyLookupValue(p.Value)))
            return false;
        var predicates = new List<IndexLookupPredicate>();
        Expression? residualPredicate = null;

        foreach (var (propertyName, valueExpression) in queryNode.InlineProperties)
        {
            if (TryMatchInlineIndexableEquality(tableName, propertyName, valueExpression, out var lookupKey))
            {
                if (!predicates.Exists(p =>
                        string.Equals(p.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase) &&
                        StructuralValueComparer.AreEqual(p.LookupKey, lookupKey)))
                {
                    // Inline properties {a:1, b:2} are AND'd — each is its own group so they intersect.
                    predicates.Add(new IndexLookupPredicate(propertyName, lookupKey, GroupId: predicates.Count));
                }
                continue;
            }

            var propertyType = ResolveQueryNodePropertyType(queryNode, propertyName);
            var predicate = new BoundComparisonExpression(
                ExpressionType.EQUALS,
                new PropertyExpression(propertyName, queryNode.VariableName, propertyType, queryNode.TableNames.Count == 1 ? tableName : null),
                valueExpression);
            residualPredicate = residualPredicate == null
                ? predicate
                : new BoundBooleanExpression(ExpressionType.AND, residualPredicate, predicate);
        }

        if (predicates.Count == 0)
            return false;

        indexScan = BuildIndexLookupPlan(
            tableName,
            queryNode.VariableName,
            OrderPredicatesByEstimatedFanout(tableName, predicates));
        if (residualPredicate != null)
            indexScan = new Operator.LogicalFilter(residualPredicate, indexScan);

        return true;
    }

    // The parser represents a signed literal as a unary minus applied to a literal.
    private bool IsPrimaryKeyLookupValue(Expression value) =>
        value is LiteralExpression or BoundParameterExpression ||
        (value is BoundFunctionExpression { FunctionName: "-", Arguments: [LiteralExpression] } &&
         _database!.ScalarFunctionRegistry.Contains("-") == false);

    private bool HasEqualityIndex(string tableName, string property, Expression key)
        => (_database!.NodeIndexes.TryGetValue(tableName, out var indexes) && indexes.HasIndex(property)) ||
           (IsPrimaryKeyLookupValue(key) &&
            _database.NodeTables.TryGetValue(tableName, out var table) && table.IsStoragePrimaryKey(property));

    private bool TryMatchInlineIndexableEquality(
        string tableName,
        string propertyName,
        Expression valueExpression,
        out object lookupKey)
    {
        lookupKey = null!;

        if (_database == null ||
            !IsSupportedIndexLookupExpression(valueExpression) ||
            !HasEqualityIndex(tableName, propertyName, valueExpression))
        {
            return false;
        }

        if (valueExpression is LiteralExpression literal)
        {
            var normalizedLiteral = Common.TypeCoercionHelper.Normalize(literal.Value);
            if (normalizedLiteral == null)
                return false;
            lookupKey = normalizedLiteral;
            return true;
        }

        lookupKey = valueExpression;
        return true;
    }

    private static LogicalTypeID ResolveQueryNodePropertyType(QueryNode queryNode, string propertyName)
    {
        foreach (var property in queryNode.PropertyExpressions)
        {
            if (string.Equals(property.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))
                return property.DataType;
        }

        return LogicalTypeID.ANY;
    }

    private bool TryBuildWhereBackedIndexPlan(
        BoundMatchClause matchClause,
        IReadOnlySet<string>? preBoundVariables,
        out Operator.LogicalOperator indexPlan,
        out Expression? residualWhere)
    {
        indexPlan = null!;
        residualWhere = null;

        if (_database == null ||
            matchClause.WherePredicate == null)
        {
            return false;
        }

        if (matchClause.QueryGraph.GetNumPatternParts() == 1)
        {
            var part = matchClause.QueryGraph.GetPatternPart(0);
            if (TryBuildWhereBackedPatternPartPlan(part, matchClause.WherePredicate, preBoundVariables, out indexPlan, out residualWhere, out _))
                return true;
        }

        if (matchClause.QueryGraph.GetNumPatternParts() == 0 &&
            matchClause.QueryGraph.GetNumQueryRels() > 0 &&
            TryBuildWhereBackedGeneralGraphPlan(
                matchClause.QueryGraph,
                matchClause.WherePredicate,
                preBoundVariables,
                out indexPlan,
                out residualWhere))
        {
            return true;
        }

        QueryNode? queryNode = null;
        if (matchClause.QueryGraph.GetNumPatternParts() == 1)
        {
            var part = matchClause.QueryGraph.GetPatternPart(0);
            if (part.GetNumNodes() == 1 && part.GetNumRels() == 0)
                queryNode = part.GetNode(0);
        }
        else if (matchClause.QueryGraph.GetNumPatternParts() == 0 &&
                 matchClause.QueryGraph.GetNumQueryNodes() == 1 &&
                 matchClause.QueryGraph.GetNumQueryRels() == 0)
        {
            queryNode = matchClause.QueryGraph.GetQueryNode(0);
        }

        if (queryNode == null ||
            !string.IsNullOrEmpty(queryNode.VariableName) &&
            preBoundVariables != null &&
            preBoundVariables.Contains(queryNode.VariableName) ||
            queryNode.TableNames.Count == 0 ||
            queryNode.InlinePropertyBag != null)
        {
            return false;
        }

        // A multi-label node pattern (:A|B) cannot be answered by the single-table index plan built
        // below without silently dropping the other labels' rows. The multi-label case where every
        // label is indexed is handled by the pattern-part path above (guarded by AllLabelsHaveIndex);
        // anything reaching here with more than one label falls back to a full scan that honors them all.
        if (queryNode.TableNames.Count > 1)
            return false;

        if (!TryExtractIndexablePredicates(
                queryNode,
                queryNode.TableNames[0],
                matchClause.WherePredicate,
                out var predicates,
                out residualWhere))
        {
            if (!TryExtractExternalIndexPredicate(
                    queryNode,
                    queryNode.TableNames[0],
                    matchClause.WherePredicate,
                    out var externalIndexLookup,
                    out residualWhere))
            {
                return false;
            }

            indexPlan = BuildExternalIndexLookupPlan(
                queryNode.TableNames[0],
                queryNode.VariableName,
                externalIndexLookup);
        }
        else
        {
            var orderedPredicates = OrderPredicatesByEstimatedFanout(queryNode.TableNames[0], predicates);
            indexPlan = BuildIndexLookupPlan(
                queryNode.TableNames[0],
                queryNode.VariableName,
                orderedPredicates);
        }

        // Pattern B: If the node had inline properties, emit them as residual filters
        if (queryNode.InlineProperties.Count > 0)
        {
            foreach (var (propName, valueExpr) in queryNode.InlineProperties)
            {
                var propertyType = ResolveQueryNodePropertyType(queryNode, propName);
                var inlinePredicate = new BoundComparisonExpression(
                    ExpressionType.EQUALS,
                    new PropertyExpression(propName, queryNode.VariableName, propertyType, queryNode.TableNames.Count == 1 ? queryNode.TableNames[0] : null),
                    valueExpr);
                residualWhere = residualWhere == null
                    ? inlinePredicate
                    : new BoundBooleanExpression(ExpressionType.AND, residualWhere, inlinePredicate);
            }
        }

        return true;
    }

    private bool TryBuildWhereBackedGeneralGraphPlan(
        QueryGraph graph,
        Expression wherePredicate,
        IReadOnlySet<string>? preBoundVariables,
        out Operator.LogicalOperator graphPlan,
        out Expression? residualWhere)
    {
        graphPlan = null!;
        residualWhere = wherePredicate;

        if (_database == null ||
            graph.GetNumQueryNodes() == 0 ||
            graph.GetNumQueryRels() == 0)
        {
            return false;
        }

        Operator.LogicalOperator? bestPlan = null;
        Expression? bestResidualWhere = wherePredicate;
        var bestScore = IndexCandidateScore.Worst;

        for (var nodeIdx = 0; nodeIdx < graph.GetNumQueryNodes(); nodeIdx++)
        {
            var candidateNode = graph.GetQueryNode(nodeIdx);
            if (!IsEligibleWhereIndexedRootNode(candidateNode, preBoundVariables))
            {
                continue;
            }

            Operator.LogicalOperator rootPlan;
            Expression? candidateResidualWhere;
            IReadOnlyList<IndexLookupPredicate>? candidatePredicates = null;
            long candidateFanout;
            int predicateCount;

            if (TryExtractIndexablePredicates(
                    candidateNode,
                    candidateNode.TableNames[0],
                    wherePredicate,
                    out var extractedPredicates,
                    out candidateResidualWhere))
            {
                candidatePredicates = extractedPredicates;
                var orderedPredicates = OrderPredicatesByEstimatedFanout(candidateNode.TableNames[0], extractedPredicates);
                rootPlan = BuildIndexLookupPlan(candidateNode.TableNames[0], candidateNode.VariableName, orderedPredicates);
                candidateFanout = EstimatePredicatesFanout(candidateNode.TableNames[0], extractedPredicates);
                predicateCount = extractedPredicates.Count;
            }
            else if (TryExtractExternalIndexPredicate(
                         candidateNode,
                         candidateNode.TableNames[0],
                         wherePredicate,
                         out var externalIndexLookup,
                         out candidateResidualWhere))
            {
                rootPlan = BuildExternalIndexLookupPlan(candidateNode.TableNames[0], candidateNode.VariableName, externalIndexLookup);
                candidateFanout = 0;
                predicateCount = 1;
            }
            else
            {
                continue;
            }

            if (!TryBuildGraphPlanFromRoot(graph, candidateNode, rootPlan, out var candidatePlan, out var cycleValidationCount))
                continue;

            var candidateResidual = candidateResidualWhere;
            var planVariables = CollectVariables(graph);
            TryApplyAdditionalNodeIndexFilters(
                graph.GetQueryNodes(),
                candidateNode.VariableName,
                preBoundVariables,
                planVariables,
                ref candidatePlan,
                ref candidateResidual,
                out var additionalIndexFilterCount,
                out var additionalFanoutPenalty);

            var candidateScore = new IndexCandidateScore(
                ScoreResidualPredicate(candidateResidual),
                -predicateCount - additionalIndexFilterCount,
                candidateFanout + additionalFanoutPenalty,
                graph.GetNumQueryRels(),
                cycleValidationCount,
                0,
                nodeIdx);
            if (bestPlan == null || candidateScore.CompareTo(bestScore) < 0)
            {
                bestPlan = candidatePlan;
                bestResidualWhere = candidateResidual;
                bestScore = candidateScore;
            }
        }

        if (bestPlan == null)
            return false;

        graphPlan = bestPlan;
        residualWhere = bestResidualWhere;
        return true;
    }

    private bool TryBuildWhereBackedPatternPartPlan(
        QueryPatternPart part,
        Expression wherePredicate,
        IReadOnlySet<string>? preBoundVariables,
        out Operator.LogicalOperator partPlan,
        out Expression? residualWhere,
        out int selectedRootIndex)
    {
        partPlan = null!;
        residualWhere = wherePredicate;
        selectedRootIndex = -1;

        if (_database == null || part.GetNumNodes() == 0)
            return false;

        Operator.LogicalOperator? bestPlan = null;
        Expression? bestResidualWhere = wherePredicate;
        var bestScore = IndexCandidateScore.Worst;

        for (var nodeIdx = 0; nodeIdx < part.GetNumNodes(); nodeIdx++)
        {
            var candidateNode = part.GetNode(nodeIdx);
            if (!IsEligibleWhereIndexedRootNode(candidateNode, preBoundVariables))
            {
                continue;
            }

            Operator.LogicalOperator candidatePlan;
            Expression? candidateResidualWhere;
            long candidateFanout;
            int predicateCount;

            if (TryExtractIndexablePredicates(
                    candidateNode,
                    candidateNode.TableNames[0],
                    wherePredicate,
                    out var candidatePredicates,
                    out candidateResidualWhere))
            {
                var orderedPredicates = OrderPredicatesByEstimatedFanout(candidateNode.TableNames[0], candidatePredicates);

                // Pattern C: For multi-label nodes, verify ALL labels have the index
                if (candidateNode.TableNames.Count > 1 && !AllLabelsHaveIndex(candidateNode, orderedPredicates))
                    continue;

                if (!TryBuildIndexedPlanForPatternRoot(part, nodeIdx, candidateNode, orderedPredicates, out candidatePlan))
                    continue;

                candidateFanout = EstimatePredicatesFanout(candidateNode.TableNames[0], candidatePredicates);
                predicateCount = candidatePredicates.Count;
            }
            else if (TryExtractExternalIndexPredicate(
                         candidateNode,
                         candidateNode.TableNames[0],
                         wherePredicate,
                         out var externalIndexLookup,
                         out candidateResidualWhere))
            {
                if (candidateNode.TableNames.Count > 1)
                    continue;

                candidatePlan = nodeIdx == 0
                    ? BuildPatternPartPlan(part, BuildExternalIndexLookupPlan(candidateNode.TableNames[0], candidateNode.VariableName, externalIndexLookup))
                    : BuildPatternPartPlanFromRoot(part, nodeIdx, BuildExternalIndexLookupPlan(candidateNode.TableNames[0], candidateNode.VariableName, externalIndexLookup));
                candidateFanout = 0;
                predicateCount = 1;
            }
            else
            {
                continue;
            }

            var candidateResidual = candidateResidualWhere;
            var planVariables = CollectVariables(part);
            TryApplyAdditionalNodeIndexFilters(
                part.GetNodes(),
                candidateNode.VariableName,
                preBoundVariables,
                planVariables,
                ref candidatePlan,
                ref candidateResidual,
                out var additionalIndexFilterCount,
                out var additionalFanoutPenalty);

            var candidateScore = new IndexCandidateScore(
                ScoreResidualPredicate(candidateResidual),
                -predicateCount - additionalIndexFilterCount,
                candidateFanout + additionalFanoutPenalty,
                part.GetNumRels(),
                0,
                GetAnchorPenalty(nodeIdx, part.GetNumNodes()),
                nodeIdx);
            if (bestPlan == null || candidateScore.CompareTo(bestScore) < 0)
            {
                bestPlan = candidatePlan;
                bestResidualWhere = candidateResidual;
                bestScore = candidateScore;
                selectedRootIndex = nodeIdx;
            }
        }

        if (bestPlan == null)
            return false;

        partPlan = bestPlan;
        residualWhere = bestResidualWhere;

        // Pattern B: For eligible root nodes with inline properties, emit them as residual filters
        if (selectedRootIndex >= 0)
        {
            var rootNode = part.GetNode(selectedRootIndex);
            if (rootNode.InlineProperties.Count > 0)
            {
                foreach (var (propName, valueExpr) in rootNode.InlineProperties)
                {
                    var propertyType = ResolveQueryNodePropertyType(rootNode, propName);
                    var inlinePredicate = new BoundComparisonExpression(
                        ExpressionType.EQUALS,
                        new PropertyExpression(propName, rootNode.VariableName, propertyType, rootNode.TableNames.Count == 1 ? rootNode.TableNames[0] : null),
                        valueExpr);
                    residualWhere = residualWhere == null
                        ? inlinePredicate
                        : new BoundBooleanExpression(ExpressionType.AND, residualWhere, inlinePredicate);
                }
            }
        }

        return true;
    }

    private static int GetAnchorPenalty(int nodeIndex, int numNodes)
    {
        if (nodeIndex < 0 || numNodes <= 1)
            return 0;

        return Math.Min(nodeIndex, numNodes - nodeIndex - 1);
    }

    private static bool TryBuildIndexedPlanForPatternRoot(
        QueryPatternPart part,
        int rootNodeIndex,
        QueryNode rootNode,
        IReadOnlyList<IndexLookupPredicate> predicates,
        out Operator.LogicalOperator plan)
    {
        plan = null!;

        if (part.HasPathVariableName())
            return false;

        foreach (var rel in part.GetRels())
        {
            if (!string.IsNullOrEmpty(rel.PathVariableName))
                return false;
        }

        Operator.LogicalOperator rootPlan;
        if (rootNode.TableNames.Count <= 1)
        {
            rootPlan = BuildIndexLookupPlan(rootNode.TableNames[0], rootNode.VariableName, predicates);
        }
        else
        {
            // Pattern C: Multi-label index scan — union index scans across all labels
            rootPlan = BuildIndexLookupPlan(rootNode.TableNames[0], rootNode.VariableName, predicates);
            for (var labelIdx = 1; labelIdx < rootNode.TableNames.Count; labelIdx++)
            {
                var nextLabelPlan = BuildIndexLookupPlan(rootNode.TableNames[labelIdx], rootNode.VariableName, predicates);
                rootPlan = new Operator.LogicalUnionAll(rootPlan, nextLabelPlan);
            }
        }

        plan = rootNodeIndex == 0
            ? BuildPatternPartPlan(part, rootPlan)
            : BuildPatternPartPlanFromRoot(part, rootNodeIndex, rootPlan);
        return true;
    }

    private static bool IsEligibleWhereIndexedRootNode(
        QueryNode queryNode,
        IReadOnlySet<string>? preBoundVariables)
    {
        // Pattern B: Allow nodes with inline properties — the inline predicates
        // become a residual filter on top of the index scan. Only reject if
        // InlinePropertyBag is set (dynamic property bag, not static inline props).
        if (queryNode.TableNames.Count == 0 ||
            queryNode.InlinePropertyBag != null)
        {
            return false;
        }

        return string.IsNullOrEmpty(queryNode.VariableName) ||
            preBoundVariables == null ||
            !preBoundVariables.Contains(queryNode.VariableName);
    }

    /// <summary>
    /// Pattern C: For multi-label nodes, verify that ALL labels have
    /// indexes on all the properties referenced by the predicates.
    /// </summary>
    private bool AllLabelsHaveIndex(QueryNode queryNode, IReadOnlyList<IndexLookupPredicate> predicates)
    {
        if (_database == null) return false;

        foreach (var tableName in queryNode.TableNames)
        {
            _database.NodeIndexes.TryGetValue(tableName, out var tableIndexes);
            foreach (var predicate in predicates)
            {
                if (tableIndexes?.HasIndex(predicate.PropertyName) != true &&
                    (predicate.IsPrefixScan || !_database.NodeTables.TryGetValue(tableName, out var table) ||
                     !table.IsStoragePrimaryKey(predicate.PropertyName)))
                    return false;
            }
        }

        return true;
    }

    private static QueryRel ReverseQueryRel(QueryRel rel)
    {
        var reversedConnections = rel.AllowedConnections
            .Select(connection => new QueryRelConnection(
                connection.TableName,
                connection.DstTableName,
                connection.SrcTableName))
            .ToList();

        return new QueryRel(
            rel.VariableName,
            rel.TableNames.ToList(),
            reversedConnections,
            ReverseArrowDirection(rel.Direction),
            rel.DstNode,
            rel.SrcNode,
            rel.PropertyExpressions.ToList(),
            rel.InlineProperties.ToList(),
            rel.InlinePropertyBag,
            rel.LowerBound,
            rel.UpperBound,
            rel.PathVariableName)
        {
            PerHopPredicate = rel.PerHopPredicate,
            PerHopRelVariable = rel.PerHopRelVariable,
            PerHopNodeVariable = rel.PerHopNodeVariable,
            PathType = rel.PathType,
            WeightProperty = rel.WeightProperty
        };
    }

    private static BogDb.Core.Parser.ArrowDirection ReverseArrowDirection(
        BogDb.Core.Parser.ArrowDirection direction)
    {
        return direction switch
        {
            BogDb.Core.Parser.ArrowDirection.RIGHT => BogDb.Core.Parser.ArrowDirection.LEFT,
            BogDb.Core.Parser.ArrowDirection.LEFT => BogDb.Core.Parser.ArrowDirection.RIGHT,
            _ => direction
        };
    }

    private static int ScoreResidualPredicate(Expression? predicate)
    {
        if (predicate == null)
            return 0;

        if (predicate is BoundBooleanExpression booleanExpr &&
            booleanExpr.ExpressionType == ExpressionType.AND &&
            booleanExpr.Right != null)
        {
            return ScoreResidualPredicate(booleanExpr.Left) + ScoreResidualPredicate(booleanExpr.Right);
        }

        return 1;
    }

    private bool TryExtractIndexablePredicate(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out string propertyName,
        out object lookupKey,
        out Expression? residualPredicate)
    {
        propertyName = string.Empty;
        lookupKey = null!;
        residualPredicate = null;

        if (TryExtractIndexablePredicates(queryNode, tableName, predicate, out var predicates, out residualPredicate))
        {
            propertyName = predicates[0].PropertyName;
            lookupKey = predicates[0].LookupKey;
            return true;
        }

        return false;
    }

    private bool TryExtractExternalIndexPredicate(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out ExternalIndexLookup externalLookup,
        out Expression? residualPredicate)
    {
        externalLookup = default!;
        residualPredicate = null;
        var found = false;
        CollectExternalIndexPredicate(queryNode, tableName, predicate, ref found, ref externalLookup, ref residualPredicate);
        return found;
    }

    private bool TryExtractIndexablePredicates(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out List<IndexLookupPredicate> predicates,
        out Expression? residualPredicate)
    {
        predicates = new List<IndexLookupPredicate>();
        residualPredicate = null;
        var groupSeq = 0;
        CollectIndexablePredicates(queryNode, tableName, predicate, predicates, ref residualPredicate, ref groupSeq);
        return predicates.Count > 0;
    }

    private void CollectIndexablePredicates(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        List<IndexLookupPredicate> predicates,
        ref Expression? residualPredicate,
        ref int groupSeq)
    {
        if (TrySimplifyPredicateBooleanNoise(predicate, out var simplifiedPredicate))
        {
            CollectIndexablePredicates(queryNode, tableName, simplifiedPredicate, predicates, ref residualPredicate, ref groupSeq);
            return;
        }

        if (TryMatchIndexableEquality(queryNode, tableName, predicate, out var propertyName, out var lookupKey))
        {
            // A standalone equality is its own AND conjunct — a fresh group, so two same-property
            // equalities intersect (contradiction => no rows) instead of unioning.
            predicates.Add(new IndexLookupPredicate(propertyName, lookupKey, GroupId: groupSeq++));
            return;
        }

        if (TryMatchIndexableInList(queryNode, tableName, predicate, out var inListPredicates))
        {
            // All members of one IN list share a group and are UNIONed together.
            var group = groupSeq++;
            foreach (var ilp in inListPredicates)
            {
                if (!predicates.Exists(p => p.GroupId == group && p.PropertyName == ilp.PropertyName &&
                                            StructuralValueComparer.AreEqual(p.LookupKey, ilp.LookupKey)))
                    predicates.Add(ilp with { GroupId = group });
            }
            return;
        }

        if (TryMatchIndexableStartsWith(queryNode, tableName, predicate, out var swPropertyName, out var swPrefix))
        {
            predicates.Add(new IndexLookupPredicate(swPropertyName, swPrefix, IsPrefixScan: true, GroupId: groupSeq++));
            return;
        }

        if (predicate is BoundBooleanExpression booleanExpr &&
            booleanExpr.ExpressionType == ExpressionType.AND &&
            booleanExpr.Right != null)
        {
            // Each side of an AND allocates its own group(s), so the two sides intersect.
            CollectIndexablePredicates(queryNode, tableName, booleanExpr.Left, predicates, ref residualPredicate, ref groupSeq);
            CollectIndexablePredicates(queryNode, tableName, booleanExpr.Right, predicates, ref residualPredicate, ref groupSeq);
            return;
        }

        // OR-of-equality-on-same-property → multi-key index lookup (UNION semantics)
        // e.g., p.name = 'Alice' OR p.name = 'Bob' → two IndexLookupPredicates in one union group
        if (predicate is BoundBooleanExpression orExpr &&
            orExpr.ExpressionType == ExpressionType.OR &&
            orExpr.Right != null &&
            TryExtractOrDisjunctsAsIndexPredicates(queryNode, tableName, predicate, out var orPredicates))
        {
            var group = groupSeq++;
            foreach (var orp in orPredicates)
            {
                if (!predicates.Exists(p => p.GroupId == group && p.PropertyName == orp.PropertyName &&
                                            StructuralValueComparer.AreEqual(p.LookupKey, orp.LookupKey)))
                    predicates.Add(orp with { GroupId = group });
            }
            return;
        }

        if (TryEvaluateConstantBooleanPredicate(predicate, out var constantValue) && constantValue)
            return;

        residualPredicate = residualPredicate == null
            ? predicate
            : new BoundBooleanExpression(ExpressionType.AND, residualPredicate, predicate);
    }

    private void CollectExternalIndexPredicate(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        ref bool found,
        ref ExternalIndexLookup externalLookup,
        ref Expression? residualPredicate)
    {
        if (TrySimplifyPredicateBooleanNoise(predicate, out var simplifiedPredicate))
        {
            CollectExternalIndexPredicate(queryNode, tableName, simplifiedPredicate, ref found, ref externalLookup, ref residualPredicate);
            return;
        }

        if (TryMatchExternalIndexPredicate(queryNode, tableName, predicate, out var matchedLookup))
        {
            if (!found)
            {
                externalLookup = matchedLookup;
                found = true;
                return;
            }
        }

        if (predicate is BoundBooleanExpression booleanExpr &&
            booleanExpr.ExpressionType == ExpressionType.AND &&
            booleanExpr.Right != null)
        {
            CollectExternalIndexPredicate(queryNode, tableName, booleanExpr.Left, ref found, ref externalLookup, ref residualPredicate);
            CollectExternalIndexPredicate(queryNode, tableName, booleanExpr.Right, ref found, ref externalLookup, ref residualPredicate);
            return;
        }

        if (TryEvaluateConstantBooleanPredicate(predicate, out var constantValue) && constantValue)
            return;

        residualPredicate = residualPredicate == null
            ? predicate
            : new BoundBooleanExpression(ExpressionType.AND, residualPredicate, predicate);
    }

    private bool TryEvaluateConstantBooleanPredicate(Expression expression, out bool value)
    {
        value = false;
        if (!TryEvaluateConstantExpression(expression, out var rawValue) || rawValue is not bool boolValue)
            return false;

        value = boolValue;
        return true;
    }

    private bool TrySimplifyPredicateBooleanNoise(Expression predicate, out Expression simplifiedPredicate)
    {
        simplifiedPredicate = predicate;

        if (predicate is not BoundBooleanExpression booleanExpression)
            return false;

        var left = booleanExpression.Left;
        var leftChanged = TrySimplifyPredicateBooleanNoise(left, out var simplifiedLeft);
        if (leftChanged)
            left = simplifiedLeft;

        Expression? right = booleanExpression.Right;
        var rightChanged = false;
        if (right != null && TrySimplifyPredicateBooleanNoise(right, out var simplifiedRight))
        {
            right = simplifiedRight;
            rightChanged = true;
        }

        if (TryEvaluateConstantBooleanPredicate(
                leftChanged || rightChanged
                    ? RebuildBooleanExpression(booleanExpression, left, right)
                    : predicate,
                out var foldedValue))
        {
            simplifiedPredicate = new LiteralExpression(foldedValue, LogicalTypeID.BOOL);
            return true;
        }

        if (booleanExpression.ExpressionType is ExpressionType.AND or ExpressionType.OR)
        {
            if (right == null)
                return leftChanged;

            var hasLeftConstant = TryEvaluateConstantBooleanPredicate(left, out var leftConstant);
            var hasRightConstant = TryEvaluateConstantBooleanPredicate(right, out var rightConstant);

            if (booleanExpression.ExpressionType == ExpressionType.AND)
            {
                if (hasLeftConstant)
                {
                    simplifiedPredicate = leftConstant ? right : new LiteralExpression(false, LogicalTypeID.BOOL);
                    return true;
                }

                if (hasRightConstant)
                {
                    simplifiedPredicate = rightConstant ? left : new LiteralExpression(false, LogicalTypeID.BOOL);
                    return true;
                }
            }
            else
            {
                if (hasLeftConstant)
                {
                    simplifiedPredicate = leftConstant ? new LiteralExpression(true, LogicalTypeID.BOOL) : right;
                    return true;
                }

                if (hasRightConstant)
                {
                    simplifiedPredicate = rightConstant ? new LiteralExpression(true, LogicalTypeID.BOOL) : left;
                    return true;
                }
            }
        }

        if (leftChanged || rightChanged)
        {
            simplifiedPredicate = RebuildBooleanExpression(booleanExpression, left, right);
            return true;
        }

        return false;
    }

    private static Expression RebuildBooleanExpression(
        BoundBooleanExpression expression,
        Expression left,
        Expression? right)
    {
        return right == null
            ? new BoundBooleanExpression(expression.ExpressionType, left)
            : new BoundBooleanExpression(expression.ExpressionType, left, right);
    }

    private bool TryEvaluateConstantExpression(Expression expression, out object? value)
    {
        value = null;

        switch (expression)
        {
            case LiteralExpression literal:
                value = TypeCoercionHelper.Normalize(literal.Value);
                return true;
            case BoundComparisonExpression comparison:
                return TryEvaluateConstantComparison(comparison, out value);
            case BoundBooleanExpression booleanExpression:
                return TryEvaluateConstantBoolean(booleanExpression, out value);
            case BoundFunctionExpression function when !function.IsAggregate:
                return TryEvaluateConstantFunction(function, out value);
            default:
                return false;
        }
    }

    private bool TryEvaluateConstantComparison(
        BoundComparisonExpression comparison,
        out object? value)
    {
        value = null;

        if (!TryEvaluateConstantExpression(comparison.Left, out var left) ||
            !TryEvaluateConstantExpression(comparison.Right, out var right))
        {
            return false;
        }

        // Kùzu parity: a comparison with a null operand is null, as at run time.
        if (ThreeValuedLogic.IsNull(left) || ThreeValuedLogic.IsNull(right))
            return true;

        var result = comparison.ExpressionType switch
        {
            ExpressionType.EQUALS => StructuralValueComparer.AreEqual(left, right),
            ExpressionType.NOT_EQUALS => !StructuralValueComparer.AreEqual(left, right),
            ExpressionType.GREATER_THAN => StructuralValueOrderComparer.CompareValues(left, right) > 0,
            ExpressionType.GREATER_THAN_EQUALS => StructuralValueOrderComparer.CompareValues(left, right) >= 0,
            ExpressionType.LESS_THAN => StructuralValueOrderComparer.CompareValues(left, right) < 0,
            ExpressionType.LESS_THAN_EQUALS => StructuralValueOrderComparer.CompareValues(left, right) <= 0,
            _ => (bool?)null
        };

        if (!result.HasValue)
            return false;

        value = result.Value;
        return true;
    }

    private bool TryEvaluateConstantBoolean(
        BoundBooleanExpression booleanExpression,
        out object? value)
    {
        value = null;

        if (!TryEvaluateConstantExpression(booleanExpression.Left, out var left))
            return false;

        // Three-valued logic, as at run time (ExpressionExecutionHelper.EvaluateBoolean).
        bool? result;
        switch (booleanExpression.ExpressionType)
        {
            case ExpressionType.NOT:
                result = ThreeValuedLogic.Not(ThreeValuedLogic.Truth(left));
                break;
            case ExpressionType.IS_NULL:
                result = ThreeValuedLogic.IsNull(left);
                break;
            case ExpressionType.IS_NOT_NULL:
                result = !ThreeValuedLogic.IsNull(left);
                break;
            case ExpressionType.AND:
            case ExpressionType.OR:
            case ExpressionType.XOR:
                if (booleanExpression.Right == null ||
                    !TryEvaluateConstantExpression(booleanExpression.Right, out var right))
                {
                    return false;
                }

                var leftTruth = ThreeValuedLogic.Truth(left);
                var rightTruth = ThreeValuedLogic.Truth(right);
                result = booleanExpression.ExpressionType switch
                {
                    ExpressionType.AND => ThreeValuedLogic.And(leftTruth, rightTruth),
                    ExpressionType.OR => ThreeValuedLogic.Or(leftTruth, rightTruth),
                    _ => ThreeValuedLogic.Xor(leftTruth, rightTruth),
                };
                break;
            default:
                return false;
        }

        value = result;
        return true;
    }

    /// <summary>
    /// The single empty row a source-less WITH or RETURN projects over. It evaluates nothing:
    /// the projection (or aggregate) planned above it evaluates each item exactly once.
    /// Passing the items here as well made every expression run twice (e.g. nextval advanced
    /// the counter by 2).
    /// </summary>
    private static Operator.LogicalOperator CreateOneRowSource(IReadOnlyList<BoundProjectionItem> items)
    {
        bool hasAggregate = items.Any(item => item.Expression.ContainsAggregate);
        return hasAggregate
            ? new Operator.LogicalSingleRow()
            : new Operator.LogicalExpressionsScan(System.Array.Empty<Expression>());
    }

    private bool TryEvaluateConstantFunction(
        BoundFunctionExpression function,
        out object? value)
    {
        value = null;

        // Named transforms can invoke a sequence or another database-registered function.
        // Both forms need the execution context and may have side effects.
        if (BogDb.Core.Function.Sequence.SequenceFunctions.IsSequenceFunction(function.FunctionName) ||
            Function.List.ListFunctions.IsNamedTransform(function.FunctionName))
            return false;

        var args = new object?[function.Arguments.Count];
        for (var i = 0; i < function.Arguments.Count; i++)
        {
            if (!TryEvaluateConstantExpression(function.Arguments[i], out args[i]))
                return false;
        }

        if (string.Equals(function.FunctionName, "case", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(function.FunctionName, "case_simple", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // receiver.key on something that is not a map is an error, raised (with the receiver's
        // text) when evaluated; leave it to run time.
        if (function.FieldReceiver != null && args.Length > 0 &&
            args[0] != null && args[0] is not System.Collections.IDictionary)
        {
            return false;
        }

        // List and map literals are built by the executor, not the dispatcher, which would
        // return null for them: [1, 2][1] = 1 would then fold to false.
        if (string.Equals(function.FunctionName, "list_literal", StringComparison.OrdinalIgnoreCase))
        {
            value = args.Select(TypeCoercionHelper.Normalize).ToList();
            return true;
        }

        if (string.Equals(function.FunctionName, "struct_literal", StringComparison.OrdinalIgnoreCase))
        {
            var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i + 1 < args.Length; i += 2)
                map[args[i]?.ToString() ?? string.Empty] = TypeCoercionHelper.Normalize(args[i + 1]);
            value = map;
            return true;
        }

        // A name the dispatcher does not know (a database-registered function, for one) can only
        // be evaluated at run time.
        if (_database?.ScalarFunctionRegistry.Contains(function.FunctionName) == true ||
            !FunctionDispatcher.IsKnown(function.FunctionName))
            return false;

        value = TypeCoercionHelper.Normalize(FunctionDispatcher.Invoke(function.FunctionName, args));
        return true;
    }

    private bool TryMatchIndexableEquality(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out string propertyName,
        out object lookupKey)
    {
        propertyName = string.Empty;
        lookupKey = null!;

        if (_database == null ||
            predicate is not BoundComparisonExpression comparisonExpr ||
            comparisonExpr.ExpressionType != ExpressionType.EQUALS)
        {
            return false;
        }

        if (TryMatchPropertyLiteralEquality(
                queryNode,
                comparisonExpr.Left,
                comparisonExpr.Right,
                tableName,
                out propertyName,
                out lookupKey))
        {
            return true;
        }

        return TryMatchPropertyLiteralEquality(
            queryNode,
            comparisonExpr.Right,
            comparisonExpr.Left,
            tableName,
            out propertyName,
            out lookupKey);
    }

    private bool TryMatchExternalIndexPredicate(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out ExternalIndexLookup lookup)
    {
        lookup = default!;

        if (_database == null ||
            queryNode.TableNames.Count != 1 ||
            !_database.TryGetExtensionService<IExternalIndexProvider>(ExternalIndexServiceNames.Provider, out var externalIndexProvider))
        {
            return false;
        }

        return externalIndexProvider.TryBindPredicate(queryNode, tableName, predicate, out lookup);
    }

    /// <summary>
    /// Recognizes <c>list_contains(LIST_LITERAL(v1, v2, ...), p.prop)</c> — the bound
    /// form of <c>WHERE p.prop IN [v1, v2, ...]</c> — and decomposes it into one
    /// IndexLookupPredicate per literal element so the planner can issue multi-key
    /// index probes instead of falling back to scan/filter.
    /// </summary>
    private bool TryMatchIndexableInList(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out List<IndexLookupPredicate> predicates)
    {
        predicates = new List<IndexLookupPredicate>();

        // Must be a BoundFunctionExpression for list_contains with 2 arguments
        if (_database == null ||
            predicate is not BoundFunctionExpression funcExpr ||
            !string.Equals(funcExpr.FunctionName, "list_contains", StringComparison.OrdinalIgnoreCase) ||
            _database.ScalarFunctionRegistry.Contains(funcExpr.FunctionName) ||
            funcExpr.Arguments.Count != 2)
        {
            return false;
        }

        if (!_database.NodeIndexes.TryGetValue(tableName, out var tableIndexes))
            return false;

        // Arguments: [0] = list expression, [1] = element (property)
        var listArg = funcExpr.Arguments[0];
        var elementArg = funcExpr.Arguments[1];

        // The element side must be a property of the query node on an indexed property
        if (elementArg is not PropertyExpression propertyExpr ||
            !string.Equals(propertyExpr.NodeVariableName, queryNode.VariableName, StringComparison.Ordinal) ||
            !tableIndexes.HasIndex(propertyExpr.PropertyName))
        {
            return false;
        }

        // The list side must be a LIST_LITERAL with all-literal elements
        if (listArg is not BoundFunctionExpression listLiteral ||
            !string.Equals(listLiteral.FunctionName, "LIST_LITERAL", StringComparison.OrdinalIgnoreCase) ||
            listLiteral.Arguments.Count == 0)
        {
            return false;
        }

        var propName = propertyExpr.PropertyName;
        foreach (var arg in listLiteral.Arguments)
        {
            if (!IsSupportedIndexLookupExpression(arg))
                return false;

            object lookupKey;
            if (arg is LiteralExpression lit)
            {
                var normalized = Common.TypeCoercionHelper.Normalize(lit.Value);
                if (normalized == null) continue;
                lookupKey = normalized;
            }
            else
            {
                lookupKey = arg;
            }

            predicates.Add(new IndexLookupPredicate(propName, lookupKey));
        }

        return predicates.Count > 0;
    }

    /// <summary>
    /// Extracts OR-of-equality-on-same-property patterns into index predicates.
    /// <c>WHERE p.name = 'Alice' OR p.name = 'Bob'</c> → two IndexLookupPredicates.
    /// Returns false if any disjunct is not an equality predicate, targets a different
    /// property, or the property is not indexed.
    /// </summary>
    private bool TryExtractOrDisjunctsAsIndexPredicates(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out List<IndexLookupPredicate> predicates)
    {
        predicates = new List<IndexLookupPredicate>();

        // Flatten the OR tree into disjuncts
        var disjuncts = new List<Expression>();
        FlattenOrDisjuncts(predicate, disjuncts);

        if (disjuncts.Count < 2)
            return false;

        string? commonPropertyName = null;
        foreach (var disjunct in disjuncts)
        {
            if (!TryMatchIndexableEquality(queryNode, tableName, disjunct, out var propName, out var lookupKey))
                return false; // Not an equality predicate — bail

            if (commonPropertyName == null)
                commonPropertyName = propName;
            else if (!string.Equals(commonPropertyName, propName, StringComparison.OrdinalIgnoreCase))
                return false; // Different properties — can't UNION

            predicates.Add(new IndexLookupPredicate(propName, lookupKey));
        }

        return predicates.Count > 0;
    }

    /// <summary>
    /// Flattens a nested OR tree into a flat list of disjuncts.
    /// <c>A OR B OR C</c> → [A, B, C]
    /// </summary>
    private static void FlattenOrDisjuncts(Expression expression, List<Expression> disjuncts)
    {
        if (expression is BoundBooleanExpression boolExpr &&
            boolExpr.ExpressionType == ExpressionType.OR &&
            boolExpr.Right != null)
        {
            FlattenOrDisjuncts(boolExpr.Left, disjuncts);
            FlattenOrDisjuncts(boolExpr.Right, disjuncts);
        }
        else
        {
            disjuncts.Add(expression);
        }
    }

    /// <summary>
    /// Recognizes <c>starts_with(p.prop, literal)</c> — the bound form of
    /// <c>WHERE p.prop STARTS WITH 'prefix'</c> — and produces a prefix scan
    /// predicate so the planner can accelerate prefix lookups via the index.
    /// </summary>
    private bool TryMatchIndexableStartsWith(
        QueryNode queryNode,
        string tableName,
        Expression predicate,
        out string propertyName,
        out object prefix)
    {
        propertyName = string.Empty;
        prefix = null!;

        // Must be starts_with function with exactly 2 arguments
        if (_database == null ||
            predicate is not BoundFunctionExpression funcExpr ||
            !string.Equals(funcExpr.FunctionName, "starts_with", StringComparison.OrdinalIgnoreCase) ||
            _database.ScalarFunctionRegistry.Contains(funcExpr.FunctionName) ||
            funcExpr.Arguments.Count != 2)
        {
            return false;
        }

        if (!_database.NodeIndexes.TryGetValue(tableName, out var tableIndexes))
            return false;

        // Arguments: [0] = string expression (property), [1] = prefix (literal)
        var stringArg = funcExpr.Arguments[0];
        var prefixArg = funcExpr.Arguments[1];

        // The string side must be a property of the query node on an indexed property
        if (stringArg is not PropertyExpression propertyExpr ||
            !string.Equals(propertyExpr.NodeVariableName, queryNode.VariableName, StringComparison.Ordinal) ||
            !tableIndexes.HasIndex(propertyExpr.PropertyName))
        {
            return false;
        }

        // The prefix side must be a string literal
        if (prefixArg is not LiteralExpression prefixLiteral ||
            prefixLiteral.Value is not string prefixStr ||
            string.IsNullOrEmpty(prefixStr))
        {
            return false;
        }

        propertyName = propertyExpr.PropertyName;
        prefix = prefixStr;
        return true;
    }

    private bool TryMatchPropertyLiteralEquality(
        QueryNode queryNode,
        Expression propertySide,
        Expression literalSide,
        string tableName,
        out string propertyName,
        out object lookupKey)
    {
        propertyName = string.Empty;
        lookupKey = null!;

        if (propertySide is not PropertyExpression propertyExpr ||
            !IsSupportedIndexLookupExpression(literalSide) ||
            !string.Equals(propertyExpr.NodeVariableName, queryNode.VariableName, StringComparison.Ordinal) ||
            !HasEqualityIndex(tableName, propertyExpr.PropertyName, literalSide))
        {
            return false;
        }

        propertyName = propertyExpr.PropertyName;
        if (literalSide is LiteralExpression literalExpr)
        {
            var normalizedLiteral = Common.TypeCoercionHelper.Normalize(literalExpr.Value);
            if (normalizedLiteral == null)
                return false;
            lookupKey = normalizedLiteral;
            return true;
        }

        lookupKey = literalSide;
        return true;
    }

    private static bool IsSupportedIndexLookupExpression(Expression expression)
    {
        return expression switch
        {
            LiteralExpression => true,
            BoundParameterExpression => true,
            BoundFunctionExpression function => function.Arguments.All(IsSupportedIndexLookupExpression),
            _ => false
        };
    }

    private readonly record struct IndexCandidateScore(
        int ResidualScore,
        int PredicateBonusPenalty,
        long FanoutPenalty,
        int TraversalPenalty,
        int CycleValidationPenalty,
        int AnchorPenalty,
        int StableOrder) : IComparable<IndexCandidateScore>
    {
        public static IndexCandidateScore Worst => new(int.MaxValue, int.MaxValue, long.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);

        public int CompareTo(IndexCandidateScore other)
        {
            var result = ResidualScore.CompareTo(other.ResidualScore);
            if (result != 0)
                return result;

            result = PredicateBonusPenalty.CompareTo(other.PredicateBonusPenalty);
            if (result != 0)
                return result;

            result = FanoutPenalty.CompareTo(other.FanoutPenalty);
            if (result != 0)
                return result;

            result = TraversalPenalty.CompareTo(other.TraversalPenalty);
            if (result != 0)
                return result;

            result = CycleValidationPenalty.CompareTo(other.CycleValidationPenalty);
            if (result != 0)
                return result;

            result = AnchorPenalty.CompareTo(other.AnchorPenalty);
            if (result != 0)
                return result;

            return StableOrder.CompareTo(other.StableOrder);
        }
    }
}
