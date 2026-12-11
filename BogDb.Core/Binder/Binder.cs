using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BogDb.Core.Catalog;
using BogDb.Core.Common;
using BogDb.Core.Parser;
using BogDb.Core.Parser.Query;
using BogDb.Core.Parser.Antlr4;

namespace BogDb.Core.Binder;

/// <summary>
/// Master class connecting Parser AST output with the stored Catalog context.
/// Validates table constraints and produces BoundStatements for the Planner.
/// Phase 8: Full QUERY / MATCH / RETURN binding pipeline.
/// </summary>
public class Binder
{
    public BinderScope Scope { get; }
    internal bool RequiresDeclaredYield { get; set; }
    public ExpressionBinder ExpressionBinder { get; }

    private readonly Catalog.Catalog _catalog;
    private readonly Func<string, List<string>>? _csvHeaderReader;
    private readonly Func<string, Extension.ExtensionOption?>? _extensionOptionResolver;
    private readonly Dictionary<string, LogicalTypeID> _parameterExpectedTypes = new(StringComparer.OrdinalIgnoreCase);
    public Catalog.Catalog Catalog => _catalog;
    public IReadOnlyDictionary<string, LogicalTypeID> ParameterExpectedTypes => _parameterExpectedTypes;
    internal Main.BogDatabase? Database { get; }
    private int _lastExpressionId;

    public Binder(
        Catalog.Catalog catalog,
        Func<string, List<string>>? csvHeaderReader = null,
        Func<string, Extension.ExtensionOption?>? extensionOptionResolver = null)
        : this(catalog, csvHeaderReader, extensionOptionResolver, null) { }

    public Binder(Catalog.Catalog catalog, Func<string, List<string>>? csvHeaderReader,
        Func<string, Extension.ExtensionOption?>? extensionOptionResolver, Main.BogDatabase? database)
    {
        Database = database;
        _catalog = catalog;
        _csvHeaderReader = csvHeaderReader;
        _extensionOptionResolver = extensionOptionResolver;
        Scope = new BinderScope();
        ExpressionBinder = new ExpressionBinder(this);
    }

    public BoundStatement Bind(Statement statement)
    {
        switch (statement.GetStatementType())
        {
            case StatementType.QUERY:
                return BindQuery((RegularQuery)statement);
            case StatementType.COPY_TO:
                return BindCopyTo((CopyTo)statement);
            case StatementType.COPY_FROM:
                return BindCopyFrom((CopyFrom)statement);
            case StatementType.CREATE_TABLE:
                return BindCreateTable((DdlStatement)statement);
            case StatementType.DROP when statement is DropSequenceStatement:
                return new BoundDropSequence();
            case StatementType.DROP:
                return BindDropTable((DropTable)statement);
            case StatementType.ALTER:
                return BindAlterTable((AlterTable)statement);
            case StatementType.CREATE_MACRO:
                return BindCreateMacro((CreateMacro)statement);
            case StatementType.ATTACH_DATABASE:
                return BindAttachDatabase((AttachDatabaseStatement)statement);
            case StatementType.DETACH_DATABASE:
                return BindDetachDatabase((DetachDatabaseStatement)statement);
            case StatementType.USE_DATABASE:
                return BindUseDatabase((UseDatabaseStatement)statement);
            case StatementType.EXTENSION:
                return BindExtensionStatement((ExtensionStatement)statement);
            case StatementType.EXPLAIN:
                return BindExplain((ExplainStatement)statement);
            case StatementType.STANDALONE_CALL_FUNCTION:
                return BindStandaloneCallFunction((StandaloneCallFunction)statement);
            case StatementType.STANDALONE_CALL:
                return BindStandaloneCall((StandaloneCall)statement);
            case StatementType.CREATE_SEQUENCE:
                return new BoundCreateSequence(Function.Sequence.SequenceDefinition.From((CreateSequenceStatement)statement));
            case StatementType.CREATE_TYPE:
                throw new NotSupportedException(
                    "CREATE TYPE is recognized by the parser but not yet implemented in the execution engine.");
            case StatementType.COMMENT_ON:
                throw new NotSupportedException(
                    "COMMENT ON is recognized by the parser but not yet implemented in the execution engine.");
            case StatementType.EXPORT_DATABASE:
                throw new NotSupportedException(
                    "EXPORT DATABASE is recognized by the parser but not yet implemented in the execution engine.");
            case StatementType.IMPORT_DATABASE:
                throw new NotSupportedException(
                    "IMPORT DATABASE is recognized by the parser but not yet implemented in the execution engine.");
            default:
                throw new NotSupportedException($"Binding engine does not support: {statement.GetStatementType()}");
        }
    }

    internal void RegisterParameterExpectedType(string parameterName, LogicalTypeID expectedType)
    {
        if (string.IsNullOrWhiteSpace(parameterName) || expectedType == LogicalTypeID.ANY)
            return;

        if (_parameterExpectedTypes.TryGetValue(parameterName, out var existingType))
        {
            if (existingType == expectedType)
                return;

            _parameterExpectedTypes[parameterName] =
                LogicalTypeUtils.IsNumerical(existingType) && LogicalTypeUtils.IsNumerical(expectedType)
                    ? LogicalTypeID.DOUBLE
                    : LogicalTypeID.ANY;
            return;
        }

        _parameterExpectedTypes[parameterName] = expectedType;
    }

    // ─── DDL ───────────────────────────────────────────────────────────────────

    private BoundCreateTableBase BindCreateTable(DdlStatement createTable)
    {
        if (createTable is CreateNodeTable { Info.IfNotExists: false } or CreateRelTable { Info.IfNotExists: false } &&
            _catalog.ContainsTable(null, createTable.TableName))
            throw new InvalidOperationException($"Table '{createTable.TableName}' already exists.");

        if (createTable is CreateNodeTable nodeTable)
        {
            var props = new List<BoundColumnDefinition>();
            foreach (var prop in nodeTable.Info.PropertyDefinitions)
            {
                var typeId = ParseLogicalType(prop.TypeName);
                props.Add(new BoundColumnDefinition(prop.Name, typeId, prop.TypeName));
            }
            return new BoundCreateNodeTable(new BoundCreateTableInfo(nodeTable.Info.TableName, props));
        }
        else if (createTable is CreateRelTable relTable)
        {
            var props = new List<BoundColumnDefinition>();
            foreach (var prop in relTable.Info.PropertyDefinitions)
            {
                var typeId = ParseLogicalType(prop.TypeName);
                props.Add(new BoundColumnDefinition(prop.Name, typeId, prop.TypeName));
            }

            var srcEntry = _catalog.GetTableEntry(relTable.SrcTableName);
            if (srcEntry == null) throw new InvalidOperationException($"Table {relTable.SrcTableName} does not exist.");
            
            var dstEntry = _catalog.GetTableEntry(relTable.DstTableName);
            if (dstEntry == null) throw new InvalidOperationException($"Table {relTable.DstTableName} does not exist.");

            foreach (var (source, target) in relTable.AdditionalConnections)
                foreach (var name in new[] { source, target })
                    if (_catalog.GetTableEntry(name) is not NodeTableCatalogEntry)
                        throw new InvalidOperationException($"Node table {name} does not exist.");

            return new BoundCreateRelTable(new BoundCreateTableInfo(relTable.Info.TableName, props), srcEntry.TableID, dstEntry.TableID);
        }
        throw new NotSupportedException("Only CreateNodeTable and CreateRelTable are supported.");
    }

    private BoundDropTable BindDropTable(DropTable dropTable)
    {
        var entry = _catalog.GetTableEntry(dropTable.TableName);
        if (entry == null) throw new InvalidOperationException($"Table {dropTable.TableName} does not exist.");
        return new BoundDropTable(entry.TableID);
    }

    private BoundAlterTable BindAlterTable(AlterTable alterTable)
    {
        var entry = _catalog.GetTableEntry(alterTable.TableName);
        if (entry == null) throw new InvalidOperationException($"Table {alterTable.TableName} does not exist.");
        return new BoundAlterTable(entry.TableID);
    }

    private static LogicalTypeID ParseLogicalType(string typeName)
        => DeclaredTypeDescriptor.Parse(typeName).RuntimeType;

    private BoundStandaloneCall BindStandaloneCall(StandaloneCall call)
    {
        var option = _extensionOptionResolver?.Invoke(call.OptionName);
        if (option == null)
            throw new InvalidOperationException($"Invalid option name: {call.OptionName}.");

        var boundValue = ExpressionBinder.BindExpression(call.OptionValue);
        ExpressionBinder.ValidateExpectedDataType(boundValue, option.Type);
        return new BoundStandaloneCall(call.OptionName, boundValue, option.Type);
    }

    private BoundStandaloneCallFunction BindStandaloneCallFunction(StandaloneCallFunction call)
    {
        var boundExpr = ExpressionBinder.BindExpression(call.FunctionExpression);
        if (boundExpr is not BoundFunctionExpression boundFunc)
            throw new InvalidOperationException("CALL function must be a function invocation.");

        return new BoundStandaloneCallFunction(boundFunc);
    }

    private BoundCreateMacro BindCreateMacro(CreateMacro createMacro)
        => new BoundCreateMacro(createMacro.Name, createMacro.Parameters, createMacro.BodyExpression);

    private BoundAttachDatabase BindAttachDatabase(AttachDatabaseStatement statement)
    {
        if (string.IsNullOrWhiteSpace(statement.Path))
            throw new InvalidOperationException("ATTACH requires a non-empty database path.");
        if (string.IsNullOrWhiteSpace(statement.Alias))
            throw new InvalidOperationException("ATTACH requires a database alias.");
        if (string.IsNullOrWhiteSpace(statement.DbType))
            throw new InvalidOperationException("ATTACH requires a dbtype.");

        return new BoundAttachDatabase(statement.Path, statement.Alias, statement.DbType, statement.Options);
    }

    private BoundDetachDatabase BindDetachDatabase(DetachDatabaseStatement statement)
    {
        if (string.IsNullOrWhiteSpace(statement.DbName))
            throw new InvalidOperationException("DETACH requires a database name.");
        return new BoundDetachDatabase(statement.DbName);
    }

    private BoundUseDatabase BindUseDatabase(UseDatabaseStatement statement)
    {
        if (string.IsNullOrWhiteSpace(statement.DbName))
            throw new InvalidOperationException("USE requires a database name.");
        return new BoundUseDatabase(statement.DbName);
    }

    private BoundExtensionStatement BindExtensionStatement(ExtensionStatement statement)
        => new(statement);

    private BoundExplain BindExplain(ExplainStatement statement)
        => new(Bind(statement.StatementToExplain), statement.ExplainType);

    // ─── QUERY ─────────────────────────────────────────────────────────────────

    public BoundRegularQuery BindQuery(RegularQuery query)
        => BindQuery(query, preserveInitialScope: false);

    internal BoundRegularQuery BindQuery(RegularQuery query, bool preserveInitialScope, HashSet<string>? callImports = null)
    {
        var bound = new BoundRegularQuery();
        bound.SetIsProfile(query.GetIsProfile());
        var imports = preserveInitialScope ? Scope.TakeSnapshot() : null;
        for (int i = 0; i < query.GetNumSingleQueries(); i++)
        {
            var single = query.GetSingleQuery(i);
            if (imports != null && ((callImports == null && i == 0) || single.Clauses.FirstOrDefault() is WithClause))
                Scope.Restore(imports);
            else
                Scope.Clear();
            var enclosingRestriction = RequiresDeclaredYield;
            try
            {
                RequiresDeclaredYield |= query.GetNumSingleQueries() > 1;
                var branch = BindSingleQuery(single, callImports);
                bound.AddSingleQuery(branch, i > 0 && query.GetIsUnionAll(i - 1));
            }
            finally
            {
                RequiresDeclaredYield = enclosingRestriction;
            }
        }
        return bound;
    }

    private NormalizedSingleQuery BindSingleQuery(SingleQuery singleQuery, HashSet<string>? callImports)
    {
        var normalized = new NormalizedSingleQuery();

        foreach (var clause in singleQuery.Clauses)
        {
            if (clause is ReadingClause reading)
            {
                var bound = BindReadingClause(reading);
                if (callImports != null && normalized.Clauses.Count == 0 && bound is BoundWithClause leading)
                {
                    // The importing WITH can read an outer value inside an expression or sort key.
                    foreach (var item in leading.ProjectionBody.ProjectionItems)
                        Planner.Planner.CollectReferencedVariables(item.Expression, callImports, null);
                    foreach (var item in leading.ProjectionBody.OrderByElements)
                        Planner.Planner.CollectReferencedVariables(item.Expression, callImports, null);
                    RequiresDeclaredYield |= callImports.Count > 0;
                }
                normalized.AddReadingClause(bound);
            }
            else if (clause is UpdatingClause updating)
                normalized.AddUpdatingClause(BindUpdatingClause(updating));
        }

        if (singleQuery.HasReturnClause())
        {
            var boundReturn = BindReturnClause(singleQuery.GetReturnClause());
            if (RequiresDeclaredYield && boundReturn.Items.Any(item => item.Expression is DynamicYieldExpression))
                throw new InvalidOperationException("An imported wildcard has no declared columns. " +
                    "Use an explicit YIELD list on the source function or return named columns.");
            normalized.SetReturnClause(boundReturn);
        }

        return normalized;
    }

    // ─── Reading Clauses ───────────────────────────────────────────────────────

    public BoundReadingClause BindReadingClause(ReadingClause clause)
    {
        return clause.ClauseType switch
        {
            ClauseType.MATCH or ClauseType.OPTIONAL_MATCH => BindMatchClause((MatchClause)clause),
            ClauseType.WITH => BindWithClause((WithClause)clause),
            ClauseType.UNWIND => BindUnwindClause((UnwindClause)clause),
            ClauseType.IN_QUERY_CALL => BindInQueryCall((InQueryCallClause)clause),
            ClauseType.CALL_SUBQUERY => BindCallSubquery((ParsedCallSubquery)clause),
            _ => throw new InvalidOperationException($"Internal error: unreachable reading clause branch: {clause.ClauseType}"),
        };
    }

    private BoundInQueryCall BindInQueryCall(InQueryCallClause clause)
    {
        var boundFuncExpr = ExpressionBinder.BindExpression(clause.FunctionExpression);
        
        var outVars = new List<Expression>();
        var yields = clause.YieldVariables.Cast<ParsedVariableExpression>();
        var functionName = clause.FunctionExpression.FunctionName;
        var columns = Database == null
            ? GraphDataScience.GdsRegistry.GetOutputColumns(functionName)
            : Database.GetTableFunctionColumns(functionName);
        var projectAll = clause.YieldAll || (clause.YieldVariables.Count == 0 && !Scope.GetAllNames().Any());
        if (projectAll && columns != null)
            yields = columns.Select(column => new ParsedVariableExpression(column, column));
        else if (projectAll)
        {
            if (RequiresDeclaredYield)
                throw new InvalidOperationException($"Table function {functionName} has no declared columns. " +
                    "Use an explicit YIELD list (for example, YIELD a, b) in UNION or a correlated CALL subquery.");
            var slot = new DynamicYieldExpression(GetUniqueExpressionName(functionName));
            outVars.Add(slot);
            Scope.AddExpression(slot.VariableName, slot);
        }

        foreach (var variable in yields)
        {
            var name = variable.HasAlias() ? variable.GetAlias() : variable.VariableName;
            var column = columns == null ? variable.VariableName :
                columns.FirstOrDefault(c => c.Equals(variable.VariableName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Table function {functionName} has no output column '{variable.VariableName}'.");
            var source = new VariableExpression(column, LogicalTypeID.ANY);
            source.SetAlias(name);
            outVars.Add(source);
            Scope.AddExpression(name, new VariableExpression(name, LogicalTypeID.ANY));
        }

        Expression? wherePredicate = null;
        if (clause.WherePredicate != null)
        {
            wherePredicate = ExpressionBinder.BindExpression(clause.WherePredicate);
            ExpressionBinder.ValidateExpectedDataType(wherePredicate, LogicalTypeID.BOOL);
        }

        return new BoundInQueryCall(boundFuncExpr, outVars, wherePredicate);
    }

    private BoundWithClause BindWithClause(WithClause withClause)
    {
        var boundBody = BindProjectionBody(withClause.ProjectionBody);
        
        // WITH limits the trailing scope. The WHERE clause depends on the projected variables.
        Scope.Clear();
        foreach (var item in boundBody.ProjectionItems)
        {
            // WITH projects a new scope. Any computed scalar alias must resolve from the
            // materialized projection slot rather than re-binding to the original expression,
            // because the original variables may be out of scope after aggregation/projection.
            // Preserve direct node/relationship pass-through aliases so property access like
            // `WITH n AS m RETURN m.age` still carries the underlying graph binding.
            var scopeExpr =
                item.Expression is VariableExpression variableExpr &&
                (variableExpr is DynamicYieldExpression ||
                 variableExpr.QueryNode != null ||
                 variableExpr.QueryRel != null ||
                 variableExpr.DataType == LogicalTypeID.NODE ||
                 variableExpr.DataType == LogicalTypeID.REL)
                    ? variableExpr.ProjectAs(item.ColumnName)
                    : new VariableExpression(item.ColumnName, item.Expression.DataType)
                    {
                        StructFields = item.Expression.StructFields,
                        KnownListElement = item.Expression.KnownListElement
                    };
            Scope.AddExpression(item.ColumnName, scopeExpr);
        }

        Expression? wherePredicate = null;
        if (withClause.WherePredicate != null)
        {
            wherePredicate = ExpressionBinder.BindExpression(withClause.WherePredicate);
            ExpressionBinder.ValidateExpectedDataType(wherePredicate, LogicalTypeID.BOOL);
        }

        return new BoundWithClause(boundBody, wherePredicate);
    }

    private BoundUnwindClause BindUnwindClause(UnwindClause unwindClause)
    {
        var expr = ExpressionBinder.BindExpression(unwindClause.Expression);
        // Register the alias as a scalar variable placeholder — PhysicalUnwind populates it
        // at runtime via context.CurrentScalarBindings[alias] = currentElement.
        var aliasVar = new VariableExpression(unwindClause.Alias, Common.LogicalTypeID.ANY)
        {
            StructFields = expr.KnownListElement?.StructFields,
            KnownListElement = expr.KnownListElement?.KnownListElement
        };
        Scope.AddExpression(unwindClause.Alias, aliasVar);
        return new BoundUnwindClause(expr, unwindClause.Alias);
    }

    private BoundCallSubquery BindCallSubquery(ParsedCallSubquery callSubquery)
    {
        var innerQuery = callSubquery.InnerQuery;
        var imports = new HashSet<string>(StringComparer.Ordinal);

        // Bind the inner query starting from the outer scope (for correlated access), then put
        // the outer scope back: the subquery's own WITH/RETURN clauses reshape the scope while
        // it is bound, and only its RETURN columns may become visible to the enclosing query.
        var outerScope = Scope.TakeSnapshot();
        BoundRegularQuery boundInner;
        try
        {
            boundInner = BindQuery(innerQuery, preserveInitialScope: true, callImports: imports);
        }
        finally
        {
            Scope.Restore(outerScope);
        }

        var correlatedVars = imports.ToList();
        var correlatedVarInfos = correlatedVars.Select(ResolveCorrelatedVarInfo).ToList();

        // Collect output column names from the inner query's RETURN clause
        var outputColumnNames = new List<string>();
        if (boundInner.GetNumSingleQueries() > 0)
        {
            var sq = boundInner.GetSingleQuery(0);
            if (sq.HasReturnClause())
            {
                foreach (var item in sq.ReturnClause!.Items)
                {
                    var ordinal = outputColumnNames.Count;
                    var shape = Expression.CommonShape(Enumerable.Range(0, boundInner.GetNumSingleQueries())
                        .Select(i => boundInner.GetSingleQuery(i).ReturnClause?.Items.ElementAtOrDefault(ordinal)?.Expression));
                    outputColumnNames.Add(item.ColumnName);
                    // Register output columns in the outer scope for downstream clauses
                    var outVar = new VariableExpression(item.ColumnName, item.Expression.DataType)
                    {
                        StructFields = shape?.StructFields,
                        KnownListElement = shape?.KnownListElement
                    };
                    if (item.Expression is VariableExpression { IsGraphEntity: true } entity &&
                        Enumerable.Range(1, boundInner.GetNumSingleQueries() - 1).All(i =>
                            HasAlignedEntity(sq.ReturnClause.Items, ordinal, entity, boundInner.GetSingleQuery(i).ReturnClause?.Items)))
                        outVar = entity.ProjectAs(item.ColumnName);
                    Scope.AddExpression(item.ColumnName, item.Expression is DynamicYieldExpression slot ? slot : outVar);
                }
            }
        }

        if (outputColumnNames.Count == 0)
            throw new InvalidOperationException(
                "CALL subquery must have a RETURN clause that produces at least one column.");

        return new BoundCallSubquery(
            boundInner, correlatedVars, correlatedVarInfos,
            outputColumnNames, callSubquery.InnerQueryText);
    }

    // Columns outside a runtime-width wildcard can be aligned from either end.
    private static bool HasAlignedEntity(IReadOnlyList<BoundProjectionItem> first, int ordinal,
        VariableExpression entity, IReadOnlyList<BoundProjectionItem>? branch)
    {
        if (branch == null) return false;
        static bool IsWildcard(BoundProjectionItem item) => item.Expression is DynamicYieldExpression;
        int index = ordinal;
        if (first.Take(ordinal).Any(IsWildcard) || branch.Take(ordinal).Any(IsWildcard))
        {
            int suffix = first.Count - ordinal - 1;
            index = branch.Count - suffix - 1;
            if (first.TakeLast(suffix).Any(IsWildcard) || branch.TakeLast(suffix).Any(IsWildcard))
                return false;
        }
        if (index < 0 || index >= branch.Count || branch[index].Expression is not VariableExpression other)
            return false;
        return entity.QueryNode != null && other.QueryNode != null &&
            entity.QueryNode.TableNames.SequenceEqual(other.QueryNode.TableNames) ||
            entity.QueryRel != null && other.QueryRel != null &&
            entity.QueryRel.TableNames.SequenceEqual(other.QueryRel.TableNames);
    }

    /// <summary>
    /// Resolves a correlated variable's node label and primary key property name
    /// from the current scope and catalog.
    /// </summary>
    private CorrelatedVarInfo ResolveCorrelatedVarInfo(string varName)
    {
        // Try to find the QueryNode for this variable in scope
        if (Scope.Contains(varName))
        {
            var scopeExpr = Scope.GetExpression(varName);
            if (scopeExpr is VariableExpression ve && ve.QueryNode != null)
            {
                var qn = ve.QueryNode;
                // Get the first table name to determine label and PK
                if (qn.TableNames.Count > 0)
                {
                    var label = qn.TableNames[0];
                    var pkName = "id"; // fallback default

                    var tableEntry = _catalog.GetTableEntry(label);
                    if (tableEntry is Catalog.NodeTableCatalogEntry nodeEntry)
                    {
                        var props = nodeEntry.GetProperties().ToList();
                        if (nodeEntry.PrimaryKeyPropertyID < props.Count)
                        {
                            pkName = props[(int)nodeEntry.PrimaryKeyPropertyID].ColumnDef.Name;
                        }
                    }

                    return new CorrelatedVarInfo(varName, label, pkName);
                }
            }
        }

        // Fallback: unknown label/PK — will need heuristic at execution time
        return new CorrelatedVarInfo(varName, "", "id")
        {
            InferredField = Scope.Contains(varName) ? null :
                new DynamicYieldField(varName, Scope.GetAllNames().Where(DynamicYieldExpression.IsSlot).ToArray())
        };
    }


    private BoundMatchClause BindMatchClause(MatchClause match)
    {
        var graph = new QueryGraph();

        for (int i = 0; i < match.GetNumPatternElements(); i++)
        {
            var element = match.GetPatternElement(i);
            var patternPart = new QueryPatternPart();
            var currentNode = BindQueryNode(element.GetFirstNodePattern(), graph);
            patternPart.AddNode(currentNode);
            for (var chainIdx = 0; chainIdx < element.GetNumPatternElementChains(); chainIdx++)
            {
                var chain = element.GetPatternElementChain(chainIdx);
                var nextNode = BindQueryNode(chain.NodePattern, graph);
                var queryRel = BindQueryRel(chain.RelPattern, currentNode, nextNode, graph);
                patternPart.AddRel(queryRel);
                patternPart.AddNode(nextNode);
                currentNode = nextNode;
            }

            if (element.HasPathName())
            {
                var pathVariableName = element.GetPathName();
                patternPart.SetPathVariableName(pathVariableName);
                if (patternPart.GetNumRels() == 1)
                {
                    patternPart.GetRel(0).PathVariableName = pathVariableName;
                }

                Scope.AddExpression(pathVariableName, new VariableExpression(pathVariableName, LogicalTypeID.ANY));
            }

            graph.AddPatternPart(patternPart);
        }

        Expression? wherePredicate = null;
        if (match.HasWherePredicate())
        {
            wherePredicate = ExpressionBinder.BindExpression(match.GetWherePredicate());
            ExpressionBinder.ValidateExpectedDataType(wherePredicate, LogicalTypeID.BOOL);
        }

        return new BoundMatchClause(graph, wherePredicate, match.ClauseType);
    }

    // ─── Updating Clauses ──────────────────────────────────────────────────────

    public BoundUpdatingClause BindUpdatingClause(UpdatingClause clause)
    {
        return clause.ClauseType switch
        {
            ClauseType.CREATE => BindCreateClause((CreateClause)clause),
            ClauseType.MERGE => BindMergeClause((MergeClause)clause),
            ClauseType.DELETE => BindDeleteClause((DeleteClause)clause),
            ClauseType.SET => BindSetClause((SetClause)clause),
            _ => throw new InvalidOperationException($"Internal error: unreachable updating clause branch: {clause.ClauseType}"),
        };
    }

    private BoundCreateClause BindCreateClause(CreateClause create)
    {
        var graph = new QueryGraph();
        for (int i = 0; i < create.PatternElements.Count; i++)
        {
            var element = create.PatternElements[i];
            var currentNode = BindQueryNode(element.GetFirstNodePattern(), graph);
            for (var chainIdx = 0; chainIdx < element.GetNumPatternElementChains(); chainIdx++)
            {
                var chain = element.GetPatternElementChain(chainIdx);
                var nextNode = BindQueryNode(chain.NodePattern, graph);
                var queryRel = BindQueryRel(chain.RelPattern, currentNode, nextNode, graph);
                currentNode = nextNode;
            }
        }
        
        var createNodes = new List<QueryNode>();
        for (int i = 0; i < graph.GetNumQueryNodes(); i++) createNodes.Add(graph.GetQueryNode(i));
        var createRels = new List<QueryRel>();
        for (int i = 0; i < graph.GetNumQueryRels(); i++) createRels.Add(graph.GetQueryRel(i));
        
        return new BoundCreateClause(createNodes, createRels);
    }

    private BoundMergeClause BindMergeClause(MergeClause merge)
    {
        var graph = new QueryGraph();
        for (int i = 0; i < merge.PatternElements.Count; i++)
        {
            var element = merge.PatternElements[i];
            var currentNode = BindQueryNode(element.GetFirstNodePattern(), graph);
            for (var chainIdx = 0; chainIdx < element.GetNumPatternElementChains(); chainIdx++)
            {
                var chain = element.GetPatternElementChain(chainIdx);
                var nextNode = BindQueryNode(chain.NodePattern, graph);
                BindQueryRel(chain.RelPattern, currentNode, nextNode, graph);
                currentNode = nextNode;
                currentNode = nextNode;
            }
        }

        var actions = new List<BoundMergeAction>();
        foreach (var action in merge.Actions)
        {
            var boundSet = BindSetClause(action.SetClause);
            actions.Add(new BoundMergeAction(action.IsOnMatch, boundSet));
        }

        return new BoundMergeClause(graph, actions);
    }

    private BoundDeleteClause BindDeleteClause(DeleteClause deleteClause)
    {
        var exprs = new List<Expression>();
        foreach (var parsed in deleteClause.Expressions)
        {
            exprs.Add(ExpressionBinder.BindExpression(parsed));
        }
        return new BoundDeleteClause(exprs, deleteClause.IsDetach);
    }

    private BoundSetClause BindSetClause(SetClause setClause)
    {
        var items = new List<Expression>();
        foreach (var parsed in setClause.SetItems)
        {
            var boundItem = ExpressionBinder.BindExpression(parsed);
            if (boundItem is BoundComparisonExpression comp && boundItem.ExpressionType == ExpressionType.EQUALS)
            {
                if (comp.Left is PropertyExpression property)
                {
                    ExpressionBinder.ValidateExpectedDataType(comp.Right, property.DataType);
                    if (parsed.GetChild(0) is ParsedPropertyExpression lhs &&
                        lhs.GetChildExpression() is ParsedVariableExpression owner)
                        RejectPrimaryKeyAssignment(owner.VariableName, property);
                }
                else if (comp.Left is VariableExpression variable &&
                    (variable.QueryNode != null || variable.QueryRel != null ||
                     variable.DataType == LogicalTypeID.NODE || variable.DataType == LogicalTypeID.REL))
                {
                    // SET n = $props and SET r = $props replace the visible property map.
                }
                else
                {
                    throw new InvalidOperationException("Left hand side of SET must be a property expression or bound node/relationship variable.");
                }
            }
            items.Add(boundItem);
        }
        return new BoundSetClause(items);
    }

    /// <summary>
    /// A node's primary key is its identity: SET on it changed the property but not the key the
    /// node is stored under, and could give two nodes the same key. Kùzu rejects it the same way.
    /// </summary>
    private void RejectPrimaryKeyAssignment(string variableName, PropertyExpression property)
    {
        if (Scope.GetExpression(variableName) is not VariableExpression { QueryNode: { } node })
            return;

        foreach (var tableName in node.TableNames)
        {
            if (_catalog.GetTableEntry(tableName) is Catalog.NodeTableCatalogEntry entry &&
                string.Equals(entry.GetPrimaryKeyName(), property.PropertyName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Cannot set property {property.PropertyName} in table {tableName} because it is used as primary key. " +
                    "Delete the node and create it again with the new key.");
            }
        }
    }

    private QueryNode BindQueryNode(NodePattern nodePattern, QueryGraph graph)
    {
        var varName = nodePattern.VariableName;

        // Already in scope — re-use the existing bound node (same variable in multiple patterns)
        if (!string.IsNullOrEmpty(varName) && Scope.Contains(varName))
        {
            var existing = Scope.GetExpression(varName);
            if (existing is VariableExpression varExpr && varExpr.QueryNode != null)
            {
                var qn = varExpr.QueryNode;
                bool found = false;
                for (int i = 0; i < graph.GetNumQueryNodes(); i++)
                {
                    if (graph.GetQueryNode(i).VariableName == varName)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) graph.AddQueryNode(qn);
                return qn;
            }
        }

        // Bind all associated table names
        var tableNames = new List<string>(nodePattern.TableNames);
        if (tableNames.Count == 0)
        {
            foreach (var entry in _catalog.GetNodeTableEntries())
                tableNames.Add(entry.Name);
            if (tableNames.Count == 0)
                throw new InvalidOperationException("No node tables exist in the catalog.");
        }
        else
        {
            // Validate every explicitly specified label exists in the catalog
            for (int i = 0; i < tableNames.Count; i++)
            {
                var name = tableNames[i];
                tableNames[i] = _catalog.GetTableEntry(name)?.Name
                    ?? throw new InvalidOperationException($"Node table '{name}' does not exist in the catalog.");
            }
        }

        // Build property list from catalog across all mapped tables
        var properties = BuildPropertyExpressions(varName, tableNames);

        var inlineProperties = new List<(string Key, Expression Value)>();
        foreach (var kvp in nodePattern.PropertyKeyValues)
        {
            var boundExpr = ExpressionBinder.BindExpression(kvp.Value);
            
            // Phase 8: Strict Semantic Validation -> Type check against property definitions.
            LogicalTypeID? commonType = null;
            bool foundProperty = false;
            foreach (var tableName in tableNames)
            {
                var entry = _catalog.GetTableEntry(tableName);
                if (entry == null) continue;
                foreach (var prop in entry.GetProperties())
                {
                    if (prop.ColumnDef.Name == kvp.Key)
                    {
                        foundProperty = true;
                        commonType = prop.ColumnDef.Type;
                        break;
                    }
                }
            }
            if (foundProperty && commonType.HasValue)
            {
                ExpressionBinder.ValidateExpectedDataType(boundExpr, commonType.Value);
            }

            inlineProperties.Add((kvp.Key, boundExpr));
        }

        var inlinePropertyBag = nodePattern.PropertyBagExpression == null
            ? null
            : ExpressionBinder.BindExpression(nodePattern.PropertyBagExpression);

        var uniqueName = GetUniqueExpressionName(varName);
        var queryNode = new QueryNode(varName, uniqueName, tableNames, properties, inlineProperties, inlinePropertyBag);

        graph.AddQueryNode(queryNode);

        // Register in scope so subsequent references resolve correctly
        if (!string.IsNullOrEmpty(varName))
        {
            // Wrap in a VariableExpression that the ExpressionBinder can locate
            var nodeVar = new VariableExpression(varName, LogicalTypeID.ANY);
            nodeVar.QueryNode = queryNode;
            Scope.AddExpression(varName, nodeVar);
        }

        return queryNode;
    }

    private QueryRel BindQueryRel(RelPattern relPattern, QueryNode srcNode, QueryNode dstNode, QueryGraph graph)
    {
        var relName = relPattern.VariableName;
        if (!string.IsNullOrEmpty(relName) && Scope.Contains(relName))
        {
            var existing = Scope.GetExpression(relName);
            if (existing is VariableExpression varExpr && varExpr.QueryRel != null)
            {
                var qr = varExpr.QueryRel;
                bool found = false;
                for (int i = 0; i < graph.GetNumQueryRels(); i++)
                {
                    if (graph.GetQueryRel(i).VariableName == relName)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) graph.AddQueryRel(qr);
                return qr;
            }
        }

        var tableNames = new List<string>(relPattern.RelTypes);
        if (tableNames.Count == 0)
        {
            foreach (var entry in _catalog.GetRelTableEntries())
                tableNames.Add(entry.Name);
            if (tableNames.Count == 0)
                throw new InvalidOperationException("No relationship tables exist in the catalog.");
        }
        
        // If empty, parse property bindings against ALL relationships in catalog, or leave loosely bound context.
        var properties = new List<PropertyExpression>();
        
        if (tableNames.Count > 0)
        {
            foreach (var tableName in tableNames)
            {
                var entry = _catalog.GetTableEntry(tableName);
                if (entry == null)
                {
                    throw new InvalidOperationException($"Relationship table '{tableName}' does not exist.");
                }
                
                foreach (var prop in BuildPropertyExpressionsForEntry(relPattern.VariableName, entry))
                {
                    // Basic distinct addition stub logic 
                    if (!properties.Exists(p => p.PropertyName == prop.PropertyName))
                    {
                        properties.Add(prop);
                    }
                }
            }
        }
        else
        {
            // Label-less relationship -> (a)-[]->(b)
            // Leave properties loosely bound as empty for now, Planner resolves physical fallback
        }

        var inlineProperties = new List<(string Key, Expression Value)>();
        foreach (var kvp in relPattern.PropertyKeyValues)
        {
            var boundExpr = ExpressionBinder.BindExpression(kvp.Value);
            
            LogicalTypeID? commonType = null;
            bool foundProperty = false;
            foreach (var tableName in tableNames)
            {
                var entry = _catalog.GetTableEntry(tableName);
                if (entry == null) continue;
                foreach (var prop in entry.GetProperties())
                {
                    if (prop.ColumnDef.Name == kvp.Key)
                    {
                        foundProperty = true;
                        commonType = prop.ColumnDef.Type;
                        break;
                    }
                }
            }
            if (foundProperty && commonType.HasValue)
            {
                ExpressionBinder.ValidateExpectedDataType(boundExpr, commonType.Value);
            }

            inlineProperties.Add((kvp.Key, boundExpr));
        }

        var inlinePropertyBag = relPattern.PropertyBagExpression == null
            ? null
            : ExpressionBinder.BindExpression(relPattern.PropertyBagExpression);

        if (relPattern.PathType is RecursivePathType.Shortest or RecursivePathType.AllShortest &&
            (!int.TryParse(relPattern.LowerBound, out var minimum) || minimum != 1))
            throw new InvalidOperationException("Lower bound of SHORTEST and ALL SHORTEST must be 1.");

        var isRecursive = relPattern.PathType != RecursivePathType.Default || relPattern.LowerBound != "1" || relPattern.UpperBound != "1";
        var allowedConnections = BuildAllowedConnections(tableNames, srcNode, dstNode, relPattern.Direction, isRecursive);
        var queryRel = new QueryRel(
            relPattern.VariableName,
            tableNames,
            allowedConnections,
            relPattern.Direction,
            srcNode,
            dstNode,
            properties,
            inlineProperties,
            inlinePropertyBag,
            relPattern.LowerBound,
            relPattern.UpperBound)
        {
            PathType = relPattern.PathType,
            WeightProperty = relPattern.WeightProperty
        };
        graph.AddQueryRel(queryRel);

        if (!string.IsNullOrEmpty(relPattern.VariableName))
        {
            var relVar = new VariableExpression(relPattern.VariableName, LogicalTypeID.REL)
            {
                QueryRel = queryRel
            };
            Scope.AddExpression(relPattern.VariableName, relVar);
        }

        if (relPattern.RecursiveFilter != null && !string.IsNullOrEmpty(relPattern.RecursiveRelVariable))
            BindPerHopComprehension(relPattern, queryRel, tableNames, dstNode);

        return queryRel;
    }

    // Binds a variable-length per-hop comprehension filter -[r:REL*lo..hi (rr, nn | WHERE …)]-> by
    // introducing temporary scope entries for the intermediate edge (rr) and node (nn) variables, binding
    // the predicate against them, then restoring scope. The bound predicate + variable names are stored on
    // the QueryRel and evaluated per hop inside RecursiveExtend to prune non-matching edges.
    private void BindPerHopComprehension(RelPattern relPattern, QueryRel queryRel, List<string> tableNames, QueryNode dstNode)
    {
        var relVarName = relPattern.RecursiveRelVariable!;
        var nodeVarName = relPattern.RecursiveNodeVariable;

        var relProps = BuildPropertyExpressions(relVarName, tableNames.ToList());
        var innerRel = new QueryRel(
            relVarName, tableNames.ToList(), queryRel.AllowedConnections.ToList(), queryRel.Direction,
            queryRel.SrcNode, queryRel.DstNode, relProps, new List<(string, Expression)>());
        var relVarExpr = new VariableExpression(relVarName, LogicalTypeID.REL) { QueryRel = innerRel };

        VariableExpression? nodeVarExpr = null;
        if (!string.IsNullOrEmpty(nodeVarName))
        {
            var nodeTableNames = dstNode.TableNames.ToList();
            var nodeProps = BuildPropertyExpressions(nodeVarName!, nodeTableNames);
            var innerNode = new QueryNode(nodeVarName!, nodeVarName!, nodeTableNames, nodeProps, new List<(string, Expression)>());
            nodeVarExpr = new VariableExpression(nodeVarName!, LogicalTypeID.NODE) { QueryNode = innerNode };
        }

        var savedRel = PushScopedExpression(relVarName, relVarExpr);
        var pushedNode = nodeVarExpr != null;
        var savedNode = pushedNode ? PushScopedExpression(nodeVarName!, nodeVarExpr!) : null;
        try
        {
            queryRel.PerHopPredicate = ExpressionBinder.BindExpression(relPattern.RecursiveFilter!);
            queryRel.PerHopRelVariable = relVarName;
            queryRel.PerHopNodeVariable = nodeVarName;
        }
        finally
        {
            if (pushedNode)
                PopScopedExpression(nodeVarName!, savedNode);
            PopScopedExpression(relVarName, savedRel);
        }
    }

    // Adds a temporary binding for <paramref name="name"/>, returning any prior binding it shadowed.
    private Expression? PushScopedExpression(string name, Expression expression)
    {
        Expression? prior = null;
        if (Scope.Contains(name))
        {
            prior = Scope.GetExpression(name);
            Scope.RemoveExpression(name);
        }
        Scope.AddLocalExpression(name, expression);
        return prior;
    }

    private void PopScopedExpression(string name, Expression? prior)
    {
        Scope.RemoveExpression(name);
        if (prior != null)
            Scope.AddLocalExpression(name, prior);
    }

    private List<QueryRelConnection> BuildAllowedConnections(
        List<string> tableNames,
        QueryNode srcNode,
        QueryNode dstNode,
        ArrowDirection direction,
        bool isRecursive)
    {
        var allowed = new List<QueryRelConnection>();
        var seen = new HashSet<QueryRelConnection>();

        foreach (var tableName in tableNames)
        {
            if (_catalog.GetTableEntry(tableName) is not BogDb.Core.Catalog.RelGroupCatalogEntry relEntry)
                continue;

            foreach (var connection in relEntry.GetConnections())
            {
                var orientedSrc = direction == ArrowDirection.LEFT ? connection.DstTableName : connection.SrcTableName;
                var orientedDst = direction == ArrowDirection.LEFT ? connection.SrcTableName : connection.DstTableName;
                AddIfLabelsAllow(new QueryRelConnection(tableName, orientedSrc, orientedDst));

                // An undirected pattern also crosses the connection backwards. Check that orientation
                // on its own: the node labels may admit it when they rule out the forward one.
                if (direction == ArrowDirection.BOTH)
                    AddIfLabelsAllow(new QueryRelConnection(tableName, connection.DstTableName, connection.SrcTableName));
            }
        }

        void AddIfLabelsAllow(QueryRelConnection candidate)
        {
            if (!isRecursive && srcNode.TableNames.Count > 0 &&
                !srcNode.TableNames.Contains(candidate.SrcTableName, StringComparer.OrdinalIgnoreCase))
                return;
            if (!isRecursive && dstNode.TableNames.Count > 0 &&
                !dstNode.TableNames.Contains(candidate.DstTableName, StringComparer.OrdinalIgnoreCase))
                return;
            if (seen.Add(candidate))
                allowed.Add(candidate);
        }

        return allowed;
    }

    private List<PropertyExpression> BuildPropertyExpressions(string varName, List<string> tableNames)
    {
        var result = new List<PropertyExpression>();
        if (tableNames.Count == 0) return result;

        var seenProperties = new HashSet<string>();

        foreach (var tableName in tableNames)
        {
            var entry = _catalog.GetTableEntry(tableName);
            if (entry == null) continue;

            foreach (var prop in entry.GetProperties())
            {
                if (seenProperties.Add(prop.ColumnDef.Name))
                {
                    var typeId = prop.ColumnDef.Type;
                    result.Add(new PropertyExpression(
                        prop.ColumnDef.Name,
                        varName,
                        typeId,
                        tableNames.Count == 1 ? tableName : null) { OwnerIsRelationship = entry is RelGroupCatalogEntry });
                }
            }
        }

        return result;
    }

    private List<PropertyExpression> BuildPropertyExpressionsForEntry(string varName, TableCatalogEntry entry)
    {
        var result = new List<PropertyExpression>();
        foreach (var prop in entry.GetProperties())
        {
            result.Add(new PropertyExpression(prop.ColumnDef.Name, varName, prop.ColumnDef.Type, entry.Name)
                { OwnerIsRelationship = entry is RelGroupCatalogEntry });
        }
        return result;
    }

    // ─── RETURN ────────────────────────────────────────────────────────────────

    // Expression source text compared without whitespace or case, so "label( n )" matches "LABEL(n)".
    private static string SourceKey(string rawName)
        => new string(rawName.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();

    private BoundReturnClause BindReturnClause(ReturnClause returnClause)
        => new BoundReturnClause(BindProjectionBody(returnClause.ProjectionBody));

    private BoundProjectionBody BindProjectionBody(ProjectionBody body)
    {
        var items = new List<BoundProjectionItem>();
        // The source text of each explicit RETURN/WITH item, by item position.
        var itemSources = new Dictionary<int, string>();

        foreach (var expr in body.ProjectionExpressions)
        {
            if (expr is ParsedStarExpression)
            {
                var expressions = Scope.GetAllExpressions().ToList();
                if (expressions.Count == 0)
                {
                    // Empty scope — this is valid after CALL fn() without YIELD.
                    // The Planner will omit the Projection node, and the ResultCollector
                    // reads rows directly from the PhysicalTableFunctionCall output.
                    continue;
                }
                foreach (var (name, e) in expressions)
                {
                    items.Add(new BoundProjectionItem(e, name));
                }
            }
            else
            {
                var boundExpr = ExpressionBinder.BindExpression(expr);
                var columnName = expr.HasAlias() ? expr.GetAlias() : expr.GetRawName();
                itemSources[items.Count] = SourceKey(expr.GetRawName());
                items.Add(new BoundProjectionItem(boundExpr, columnName));
            }
        }

        var orderByElements = new List<BoundOrderByElement>();
        if (body.OrderByElements.Count > 0)
        {
            // Bind sort expressions against the projected columns, including aliases inside
            // arithmetic and function calls. Unprojected input names remain visible.
            var priorBindings = new Dictionary<string, Expression?>(StringComparer.OrdinalIgnoreCase);
            var projectedItems = new Dictionary<int, ProjectedColumnExpression>();
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var name = item.ColumnName;
                    if (priorBindings.ContainsKey(name)) continue;
                    var variable = item.Expression as VariableExpression;
                    var projected = new ProjectedColumnExpression(name, item.Expression.DataType, i)
                    {
                        StructFields = item.Expression.StructFields,
                        KnownListElement = item.Expression.KnownListElement,
                        QueryNode = variable?.QueryNode,
                        QueryRel = variable?.QueryRel
                    };
                    projectedItems[i] = projected;
                    if (Scope.Contains(name))
                    {
                        priorBindings.Add(name, Scope.GetExpression(name));
                        Scope.ReplaceExpression(name, name, projected);
                    }
                    else
                    {
                        priorBindings.Add(name, null);
                        Scope.AddLocalExpression(name, projected);
                    }
                }

                foreach (var element in body.OrderByElements)
                {
                    // Kùzu parity: a sort key written like a projected expression, such as
                    // ORDER BY label(n) after RETURN label(n), count(*), reads that column. Rebinding
                    // it would refer to n, which aggregation no longer provides.
                    var key = SourceKey(element.Expression.GetRawName());
                    var match = itemSources.FirstOrDefault(pair => pair.Value == key && projectedItems.ContainsKey(pair.Key));
                    var bound = match.Value != null
                        ? projectedItems[match.Key]
                        : ExpressionBinder.BindExpression(element.Expression);
                    orderByElements.Add(new BoundOrderByElement(bound, element.IsAscending));
                }
            }
            finally
            {
                foreach (var (name, prior) in priorBindings)
                {
                    if (prior == null) Scope.RemoveExpression(name);
                    else Scope.ReplaceExpression(name, name, prior);
                }
            }
        }

        Expression? skipExpr = null;
        if (body.SkipExpression != null)
        {
            skipExpr = ExpressionBinder.BindExpression(body.SkipExpression);
            ExpressionBinder.ValidateExpectedDataType(skipExpr, LogicalTypeID.INT64);
            if (skipExpr is not LiteralExpression && skipExpr is not BoundParameterExpression)
                throw new InvalidOperationException("The expression in a SKIP clause must evaluate to a constant or a parameter.");
        }

        Expression? limitExpr = null;
        if (body.LimitExpression != null)
        {
            limitExpr = ExpressionBinder.BindExpression(body.LimitExpression);
            ExpressionBinder.ValidateExpectedDataType(limitExpr, LogicalTypeID.INT64);
            if (limitExpr is not LiteralExpression && limitExpr is not BoundParameterExpression)
                throw new InvalidOperationException("The expression in a LIMIT clause must evaluate to a constant or a parameter.");
        }

        if (body.IsDistinct && orderByElements.Count > 0)
        {
            foreach (var orderElem in orderByElements)
            {
                if (orderElem.Expression is not ProjectedColumnExpression &&
                    !items.Any(item => ExpressionBinder.AreEquivalent(orderElem.Expression, item.Expression)))
                    throw new InvalidOperationException("In a WITH/RETURN with DISTINCT, all expressions in ORDER BY must appear in the projection.");
            }
        }

        return new BoundProjectionBody(body.IsDistinct, items, orderByElements, skipExpr, limitExpr);
    }

    // ─── COPY FROM (pre-existing) ──────────────────────────────────────────────

    private BoundStatement BindCopyTo(CopyTo copyTo)
    {
        var boundQuery = BindQuery(copyTo.Query);
        if (boundQuery.GetNumSingleQueries() == 0 ||
            !boundQuery.GetSingleQuery(0).HasReturnClause())
        {
            throw new InvalidOperationException("COPY TO requires a query with a RETURN clause.");
        }

        var columnNames = boundQuery.GetSingleQuery(0).ReturnClause!.Items
            .Select(item => item.ColumnName)
            .ToList();
        return new BoundCopyTo(boundQuery, copyTo.FilePath, columnNames);
    }

    private BoundStatement BindCopyFrom(CopyFrom copyFrom)
    {
        var tableEntry = _catalog.GetTableEntry(copyFrom.TableName) as TableCatalogEntry
            ?? throw new InvalidOperationException($"Table '{copyFrom.TableName}' does not exist.");

        List<string> columnOrder;
        if (Processor.Operator.Persistent.CopyNode.IsParquetFile(copyFrom.FilePath))
        {
            columnOrder = ReadParquetColumnNames(copyFrom.FilePath);
        }
        else
        {
            columnOrder = _csvHeaderReader != null
                ? _csvHeaderReader(copyFrom.FilePath)
                : ReadCsvHeader(copyFrom.FilePath);
        }

        if (copyFrom.Columns is { } columns)
        {
            if (columns.Count != columnOrder.Count || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
                throw new InvalidOperationException("COPY column list must name each input column once.");
            columnOrder = columns.ToList();
        }
        else if (tableEntry is NodeTableCatalogEntry { HasSerialKey: true } serial &&
            columnOrder.Contains(serial.GetPrimaryKeyName()!, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Specify an explicit COPY column list to import a SERIAL primary key.");
        ValidateCopyFromColumns(tableEntry, columnOrder);
        return new BoundCopyFrom(copyFrom.TableName, copyFrom.FilePath, columnOrder);
    }

    private static List<string> ReadParquetColumnNames(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"COPY source file '{filePath}' does not exist.", filePath);

        using var stream = File.OpenRead(filePath);
        var schema = Parquet.ParquetReader.ReadSchemaAsync(stream).GetAwaiter().GetResult();
        var columns = schema.GetDataFields()
            .Select(f => f.Name)
            .ToList();

        if (columns.Count == 0)
            throw new InvalidOperationException($"COPY source file '{filePath}' has no columns.");

        return columns;
    }

    private static List<string> ReadCsvHeader(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"COPY source file '{filePath}' does not exist.", filePath);

        var headerLine = File.ReadLines(filePath).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(headerLine))
            throw new InvalidOperationException($"COPY source file '{filePath}' is empty.");

        var columns = headerLine
            .Split(',', StringSplitOptions.TrimEntries)
            .Select(column => column.Trim())
            .ToList();

        if (columns.Count == 0 || columns.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException($"COPY source file '{filePath}' has an invalid header row.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (!seen.Add(column))
                throw new InvalidOperationException($"COPY source file '{filePath}' contains duplicate column '{column}'.");
        }

        return columns;
    }

    private static void ValidateCopyFromColumns(TableCatalogEntry tableEntry, IReadOnlyList<string> columnOrder)
    {
        var actual = new HashSet<string>(columnOrder, StringComparer.OrdinalIgnoreCase);

        if (tableEntry is RelGroupCatalogEntry)
        {
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "from_id",
                "to_id"
            };
            foreach (var property in tableEntry.GetProperties())
                expected.Add(property.ColumnDef.Name);

            ValidateCopyHeaderMatches(tableEntry.Name, expected, actual);
            return;
        }

        if (tableEntry is NodeTableCatalogEntry nodeEntry)
        {
            var expected = new HashSet<string>(
                tableEntry.GetProperties().Select(property => property.ColumnDef.Name),
                StringComparer.OrdinalIgnoreCase);
            if (nodeEntry.HasSerialKey && !actual.Contains(nodeEntry.GetPrimaryKeyName()!))
                expected.Remove(nodeEntry.GetPrimaryKeyName()!);
            ValidateCopyHeaderMatches(tableEntry.Name, expected, actual);
            return;
        }

        throw new NotSupportedException($"COPY FROM is not supported for table '{tableEntry.Name}'.");
    }

    private static void ValidateCopyHeaderMatches(
        string tableName,
        HashSet<string> expected,
        HashSet<string> actual)
    {
        if (expected.SetEquals(actual))
            return;

        var missing = expected.Except(actual, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        var extra = actual.Except(expected, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        var details = new List<string>();
        if (missing.Count > 0)
            details.Add($"missing: {string.Join(", ", missing)}");
        if (extra.Count > 0)
            details.Add($"unexpected: {string.Join(", ", extra)}");

        throw new InvalidOperationException(
            $"COPY source columns do not match table '{tableName}' schema ({string.Join("; ", details)}).");
    }

    // ─── Helpers ───────────────────────────────────────────────────────────────

    public string GetUniqueExpressionName(string name)
        => $"_{_lastExpressionId++}_{name}";
}
