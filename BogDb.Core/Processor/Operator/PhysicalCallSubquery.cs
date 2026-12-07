using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BogDb.Core.Binder;
using BogDb.Core.Main;

namespace BogDb.Core.Processor.Operator;

/// <summary>
/// Physical operator for CALL { subquery } execution.
///
/// For non-correlated subqueries:
///   Materializes the inner plan results once (on first call), then for each
///   outer-side row, emits cross-product rows (outer × inner).
///
/// Correlated subqueries run a fresh physical plan per outer row. Each branch's
/// importing WITH reads the captured row. Writing subqueries also run once per row.
/// </summary>
public sealed class PhysicalCallSubquery : PhysicalOperator
{
    internal Planner.Operator.LogicalOperator? CorrelatedPlan { get; init; }
    internal DynamicYieldExpression[] ExportedWildcards { get; init; } = [];
    private readonly Queue<ExecutionState> _buffered = new();
    private bool _discoveryRegistered;

    private readonly PhysicalOperator _outerChild;
    private readonly PhysicalOperator _innerRoot;
    private readonly IReadOnlyList<string> _correlatedVariables;
    private readonly IReadOnlyList<CorrelatedVarInfo>? _correlatedVarInfos;
    private readonly IReadOnlyList<string> _outputColumnNames;
    private readonly string? _innerQueryText;
    private readonly bool _isCorrelated;
    private readonly bool _runPerOuterRow;
    private readonly BogDatabase? _database;

    private const string ImportParameterPrefix = "__bogdb_call_import_";

    // Non-correlated: materialized inner results
    private List<ExecutionState>? _materializedInnerResults;
    // Correlated: materialized inner results for current outer row
    private List<ExecutionState>? _correlatedInnerResults;
    private int _currentInnerIdx;
    private ExecutionState? _currentOuterState;
    private bool _outerExhausted;

    public PhysicalCallSubquery(
        PhysicalOperator outerChild,
        PhysicalOperator innerRoot,
        IReadOnlyList<string> correlatedVariables,
        IReadOnlyList<CorrelatedVarInfo>? correlatedVarInfos,
        IReadOnlyList<string> outputColumnNames,
        string? innerQueryText,
        BogDatabase? database,
        uint id,
        bool innerQueryWrites = false)
        : base(PhysicalOperatorType.CALL_SUBQUERY, id)
    {
        _outerChild = outerChild;
        _innerRoot = innerRoot;
        _correlatedVariables = correlatedVariables;
        _correlatedVarInfos = correlatedVarInfos;
        _outputColumnNames = outputColumnNames;
        _innerQueryText = innerQueryText;
        _isCorrelated = correlatedVariables.Count > 0;
        _runPerOuterRow = _isCorrelated || innerQueryWrites;
        _database = database;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (_runPerOuterRow)
        {
            if (_buffered.TryDequeue(out var next))
            {
                context.RestoreState(next);
                return true;
            }
            if (!_discoveryRegistered)
            {
                foreach (var slot in ExportedWildcards)
                    context.AdvanceYieldSources[slot.VariableName] = () => BufferNext(context);
                _discoveryRegistered = true;
            }
            return GetNextPerOuterRow(context);
        }
        return GetNextNonCorrelated(context);
    }

    /// <summary>
    /// Non-correlated: materialize inner results once, then cross-product
    /// with outer rows.
    /// </summary>
    private bool GetNextNonCorrelated(ExecutionContext context)
    {
        if (_materializedInnerResults == null)
        {
            _materializedInnerResults = MaterializeInnerPlan(context);
            _currentInnerIdx = 0;
            _outerExhausted = false;
            _currentOuterState = null;
        }

        if (_materializedInnerResults.Count == 0)
            return false;

        while (true)
        {
            if (_currentOuterState != null && _currentInnerIdx < _materializedInnerResults.Count)
            {
                var innerState = _materializedInnerResults[_currentInnerIdx++];
                PublishResult(context, _currentOuterState, innerState);
                return true;
            }

            if (_outerExhausted)
                return false;

            if (_currentOuterState != null)
                context.RestoreState(_currentOuterState);
            if (!_outerChild.GetNextTuple(context))
            {
                _outerExhausted = true;
                return false;
            }

            _currentOuterState = context.CaptureState();
            _currentInnerIdx = 0;
        }
    }

    /// <summary>
    /// Correlated or writing: for each outer row, re-execute the inner query
    /// with that row's correlated values imported.
    /// </summary>
    private bool GetNextPerOuterRow(ExecutionContext context)
    {
        while (true)
        {
            if (_correlatedInnerResults != null && _currentInnerIdx < _correlatedInnerResults.Count)
            {
                var innerState = _correlatedInnerResults[_currentInnerIdx++];
                PublishResult(context, _currentOuterState!, innerState);
                return true;
            }

            if (_currentOuterState != null)
                context.RestoreState(_currentOuterState);
            if (_outerExhausted) return false;
            if (!_outerChild.GetNextTuple(context))
            {
                _outerExhausted = true;
                foreach (var slot in ExportedWildcards)
                    context.AdvanceYieldSources.Remove(slot.VariableName);
                return false;
            }

            _currentOuterState = context.CaptureState();
            _correlatedInnerResults = ExecuteInnerForOuterRow(context, _currentOuterState);
            _currentInnerIdx = 0;
        }
    }

    private bool BufferNext(ExecutionContext context)
    {
        var current = context.CaptureState();
        try
        {
            if (!GetNextPerOuterRow(context)) return false;
            _buffered.Enqueue(context.CaptureState());
            return true;
        }
        finally { context.RestoreState(current); }
    }

    private void PublishResult(ExecutionContext context, ExecutionState outer, ExecutionState inner)
    {
        context.RestoreState(outer);
        if (inner.CurrentProjectionRow is not { } row)
            return;
        context.CurrentProjectionRow = row;
        for (int i = 0; i < Math.Min(_outputColumnNames.Count, row.Length); i++)
        {
            var name = _outputColumnNames[i];
            (context.CurrentScalarBindings ??= new())[name] = row[i];
            if (inner.CurrentVariableIds?.TryGetValue(name, out var id) == true)
                (context.CurrentVariableIds ??= new())[name] = id;
            if (inner.CurrentVariableProperties?.TryGetValue(name, out var props) == true)
                (context.CurrentVariableProperties ??= new())[name] = props;
        }
    }

    /// <summary>
    /// Runs the inner query once for one outer row, importing that row's correlated variables.
    /// </summary>
    private List<ExecutionState> ExecuteInnerForOuterRow(
        ExecutionContext context, ExecutionState outerState)
    {
        if (CorrelatedPlan != null)
        {
            // Bindings enter through the importing WITH in each branch. Build-side
            // scans and earlier UNION branches must never replace that input row.
            var inner = new PlanMapper(_database).MapCallInner(CorrelatedPlan, outerState);
            var child = context.CreateSubqueryContext(outerState);
            var rows = new List<ExecutionState>();
            try
            {
                while (inner.GetNextTuple(child))
                    rows.Add(child.CaptureState());
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"CALL subquery failed: {ex.Message}", ex);
            }

            foreach (var slot in ExportedWildcards)
                if (child.YieldColumns.TryGetValue(slot.VariableName, out var columns))
                    context.RegisterYieldColumns(slot, columns);
            return rows;
        }
        if (_database == null || string.IsNullOrEmpty(_innerQueryText))
            throw new InvalidOperationException("CALL subquery cannot run: its query text is not available.");

        var (queryText, imports) = BuildImportedQuery(outerState, context);
        return ExecuteQueryPipeline(queryText, imports, context);
    }

    /// <summary>
    /// Puts an import prefix in front of the unchanged inner query text. Node variables are
    /// re-matched by primary key; any other value (UNWIND alias, scalar, list, map) is passed
    /// as a query parameter. The inner query's own leading WITH then projects them as written,
    /// so its aliases, WHERE, ORDER BY and LIMIT still apply.
    /// </summary>
    private (string QueryText, Dictionary<string, object?> Parameters) BuildImportedQuery(ExecutionState outerState, ExecutionContext context)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_correlatedVariables.Count == 0)
            return (_innerQueryText!, parameters);

        var matches = new StringBuilder();
        var imports = new List<string>();
        int nextParameter = 0;
        for (int i = 0; i < _correlatedVariables.Count; i++)
        {
            var name = _correlatedVariables[i];
            var info = _correlatedVarInfos != null && i < _correlatedVarInfos.Count ? _correlatedVarInfos[i] : null;
            string parameter;
            do
            {
                parameter = ImportParameterPrefix + nextParameter++;
            } while (_innerQueryText!.Contains(parameter, StringComparison.OrdinalIgnoreCase) ||
                     outerState.ParameterBindings?.ContainsKey(parameter) == true);

            if (info != null && !string.IsNullOrEmpty(info.NodeLabel))
            {
                var key = GetOuterPropertyValue(outerState, name, info.PrimaryKeyPropertyName);
                key ??= outerState.CurrentVariableIds?.GetValueOrDefault(name);
                parameters[parameter] = key;
                if (key == null)
                    matches.Append("OPTIONAL ");
                matches.Append($"MATCH ({Identifier(name)}:{Identifier(info.NodeLabel)} " +
                               $"{{{Identifier(info.PrimaryKeyPropertyName)}: ${parameter}}}) ");
                imports.Add(Identifier(name));
            }
            else if (info?.InferredField is { } field)
            {
                parameters[parameter] = ExpressionExecutionHelper.Evaluate(field, context);
                imports.Add($"${parameter} AS {Identifier(name)}");
            }
            else if (outerState.CurrentScalarBindings != null &&
                     outerState.CurrentScalarBindings.TryGetValue(name, out var value))
            {
                parameters[parameter] = value;
                imports.Add($"${parameter} AS {Identifier(name)}");
            }
            else
            {
                throw new InvalidOperationException(
                    $"CALL subquery cannot import '{name}': only node variables with a primary key and plain values can be imported.");
            }
        }

        return ($"{matches}WITH {string.Join(", ", imports)} {_innerQueryText}", parameters);
    }

    /// <summary>
    /// Gets a property value for a correlated variable from the outer execution state.
    /// </summary>
    private static object? GetOuterPropertyValue(
        ExecutionState outerState, string varName, string propertyName)
    {
        // Check variable properties first
        if (outerState.CurrentVariableProperties != null &&
            outerState.CurrentVariableProperties.TryGetValue(varName, out var props) &&
            props.TryGetValue(propertyName, out var val))
        {
            return val;
        }

        // Fall back to scalar bindings
        if (outerState.CurrentScalarBindings != null &&
            outerState.CurrentScalarBindings.TryGetValue($"{varName}.{propertyName}", out var scalarVal))
        {
            return scalarVal;
        }

        return null;
    }

    /// <summary>Writes a name as a Cypher identifier, backtick-quoting it when needed.</summary>
    private static string Identifier(string name)
        => Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$") ? name : $"`{name.Replace("`", "``")}`";

    /// <summary>
    /// Executes a Cypher query string through a fresh parse → bind → plan → execute pipeline.
    /// Returns the result rows as ExecutionState snapshots.
    /// </summary>
    private List<ExecutionState> ExecuteQueryPipeline(
        string queryText, IReadOnlyDictionary<string, object?> imports, ExecutionContext outerContext)
    {
        var results = new List<ExecutionState>();

        try
        {
            // Parse
            var inputStream = new Antlr4.Runtime.AntlrInputStream(queryText);
            var lexer = new CypherLexer(inputStream);
            lexer.RemoveErrorListeners();
            var tokenStream = new Antlr4.Runtime.CommonTokenStream(lexer);
            var parser = new CypherParser(tokenStream);
            parser.RemoveErrorListeners();
            var root = parser.ku_Statements();

            var transformer = new BogDb.Core.Parser.Antlr4.Transformer(root);
            var statements = transformer.Transform();
            if (statements.Count != 1 || statements[0] is not BogDb.Core.Parser.RegularQuery regularQuery)
                throw new InvalidOperationException("the subquery is not a single query.");

            // Bind
            var binder = new BogDb.Core.Binder.Binder(_database!.Catalog, null, null, _database);
            var boundQuery = binder.BindQuery(regularQuery);

            // Plan
            var planner = new BogDb.Core.Planner.Planner(_database);
            var plan = planner.GetBestPlan(boundQuery);

            // Optimize
            var optimizer = new BogDb.Core.Optimizer.Optimizer(_database);
            optimizer.Optimize(plan);

            // Map to physical
            var planMapper = new PlanMapper(_database);
            var physicalPlan = planMapper.MapLogicalPlanToPhysical(plan);

            // Execute with a fresh context sharing the same transaction
            var innerContext = new ExecutionContext(
                outerContext.Transaction, outerContext.BufferManager, outerContext.Database)
            {
                QueryMetrics = outerContext.QueryMetrics
            };
            var parameters = outerContext.ParameterBindings == null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : new Dictionary<string, object?>(outerContext.ParameterBindings);
            foreach (var (name, value) in imports)
                parameters[name] = value;
            innerContext.ParameterBindings = parameters;

            while (physicalPlan.LastOperator.GetNextTuple(innerContext))
            {
                results.Add(innerContext.CaptureState());
            }
        }
        catch (Exception ex)
        {
            // Surface the failure: silently returning no rows hid broken subqueries (and
            // their skipped writes) behind a successful outer query.
            throw new InvalidOperationException($"CALL subquery failed: {ex.Message}", ex);
        }

        return results;
    }

    private List<ExecutionState> MaterializeInnerPlan(ExecutionContext context)
    {
        var results = new List<ExecutionState>();
        var savedState = context.CaptureState();

        while (_innerRoot.GetNextTuple(context))
        {
            results.Add(context.CaptureState());
        }

        context.RestoreState(savedState);
        return results;
    }
}
