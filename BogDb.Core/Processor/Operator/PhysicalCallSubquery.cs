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
    internal Planner.Operator.LogicalOperator? PerRowPlan { get; init; }
    internal DynamicYieldExpression[] ExportedWildcards { get; init; } = [];
    private readonly Queue<ExecutionState> _buffered = new();
    private bool _discoveryRegistered;
    private readonly Dictionary<string, PositionalYieldSchema> _fallbackSchemas = new();
    private readonly Dictionary<string, (int Width, bool HasFallback)> _invocationWidths = new();

    private readonly PhysicalOperator _outerChild;
    private readonly PhysicalOperator _innerRoot;
    private readonly IReadOnlyList<string> _correlatedVariables;
    private readonly IReadOnlyList<CorrelatedVarInfo>? _correlatedVarInfos;
    private readonly IReadOnlyList<string> _outputColumnNames;
    private readonly string? _innerQueryText;
    private readonly bool _isCorrelated;
    private readonly bool _runPerOuterRow;
    private readonly bool _innerQueryWrites;
    private readonly BogDatabase? _database;

    private const string ImportParameterPrefix = "__bogdb_call_import_";

    // Non-correlated: materialized inner results
    private List<ExecutionState>? _materializedInnerResults;
    // Correlated: materialized inner results for current outer row
    private List<ExecutionState>? _correlatedInnerResults;
    private int _currentInnerIdx;
    private ExecutionState? _currentOuterState;
    private bool _outerExhausted;
    private ExecutionState? _lastOuterInput;
    private sealed record Invocation(PhysicalOperator Plan, ExecutionContext Context);
    private readonly Queue<(Projection.PhysicalProjection.PreparedRow Outer, Invocation? Prepared)> _pendingInvocations = new();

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
        _innerQueryWrites = innerQueryWrites;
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
            var hasRow = GetNextPerOuterRow(context);
            foreach (var slot in ExportedWildcards)
            {
                var key = slot.VariableName;
                if (!context.InferredUnionSlots.ContainsKey(key)) continue;
                var names = context.YieldColumns[key];
                if (!names.Any(name => context.HasYieldConflict(slot, name))) continue;
                // A later invocation may replace the fallback names. Only a collision
                // in the final schema makes this CALL invalid.
                ResolveInferredNames(context, key);
                context.RegisterYieldColumns(slot, names);
            }
            return hasRow;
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

            Invocation? invocation = null;
            ExecutionState? input;
            if (_pendingInvocations.TryDequeue(out var pending))
            {
                input = pending.Outer.Take();
                if (input == null) continue; // DISTINCT rejected this candidate.
                invocation = pending.Prepared;
            }
            else
            {
                input = ReadOuterInput(context);
                if (input == null) return false;
            }
            _currentOuterState = input;
            _correlatedInnerResults = ExecuteInnerForOuterRow(context, input, invocation);
            _currentInnerIdx = 0;
        }
    }

    private ExecutionState? ReadOuterInput(ExecutionContext context) => ReadOuterInput(context, false, out _);

    private ExecutionState? ReadOuterInput(ExecutionContext context, bool discovering, out Projection.PhysicalProjection.PreparedRow? row)
    {
        row = null;
        if (_outerExhausted)
        {
            if (!discovering) _outerChild.FinishDiscovery();
            return null;
        }
        if (_lastOuterInput != null) context.RestoreState(_lastOuterInput);
        if (discovering)
        {
            row = _outerChild.ReadForDiscovery(context, _correlatedVariables, allowConditional: true);
            if (row != null) return _lastOuterInput = row.Preview;
        }
        else if (_outerChild.GetNextTuple(context))
            return _lastOuterInput = context.CaptureState();

        _outerExhausted = true;
        foreach (var slot in ExportedWildcards)
            context.AdvanceYieldSources.Remove(slot.VariableName);
        return null;
    }

    private Invocation CreateInvocation(ExecutionContext context, ExecutionState input)
    {
        var plan = new PlanMapper(_database).MapCallInner(PerRowPlan!, input);
        var child = context.CreateSubqueryContext(input);
        child.PerRowExports = ExportedWildcards;
        return new(plan, child);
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
            context.BindProjectedEntity(name, row[i]);
        }
    }

    /// <summary>
    /// Runs the inner query once for one outer row, importing that row's correlated variables.
    /// </summary>
    private List<ExecutionState> ExecuteInnerForOuterRow(
        ExecutionContext context, ExecutionState outerState, Invocation? invocation)
    {
        if (PerRowPlan != null)
        {
            // Bindings enter through the importing WITH in each branch. Build-side
            // scans and earlier UNION branches must never replace that input row.
            invocation ??= CreateInvocation(context, outerState);
            var child = invocation.Context;
            var rows = new List<ExecutionState>();
            try
            {
                while (invocation.Plan.GetNextTuple(child))
                    rows.Add(child.CaptureState());
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"CALL subquery failed: {ex.Message}", ex);
            }

            foreach (var slot in ExportedWildcards)
                if (child.YieldColumns.TryGetValue(slot.VariableName, out var columns))
                    ExportYieldColumns(context, slot, columns, child.InferredUnionSlots.GetValueOrDefault(slot.VariableName), rows);
            return rows;
        }
        if (_database == null || string.IsNullOrEmpty(_innerQueryText))
            throw new InvalidOperationException("CALL subquery cannot run: its query text is not available.");

        var (queryText, imports) = BuildImportedQuery(outerState, context);
        return ExecuteQueryPipeline(queryText, imports, context);
    }

    // An empty first UNION arm borrows names from the right for this invocation.
    // Keep its cells positional until another outer row reveals the first arm's names.
    private void ExportYieldColumns(ExecutionContext context, DynamicYieldExpression slot, HashSet<string> names,
        int sourceArm, List<ExecutionState> rows)
    {
        var key = slot.VariableName;
        bool inferred = sourceArm > 0;
        // Sparse invocations may contribute different field names. Once a UNION
        // borrows a positional row, its width must fit each individual invocation.
        if (_invocationWidths.TryGetValue(key, out var previous) && previous.Width != names.Count)
        {
            if (inferred || previous.HasFallback)
                throw new InvalidOperationException("UNION branches must return the same number of columns.");
            _invocationWidths[key] = (-1, false); // Multiple observed widths cannot fit one fallback.
        }
        else _invocationWidths[key] = (names.Count, inferred || previous.HasFallback);
        if (!inferred)
        {
            if (context.InferredUnionSlots.Remove(key))
                context.YieldColumns[key].Clear();
            context.RegisterYieldColumns(slot, names);
            return;
        }

        if (!context.YieldColumns.TryGetValue(key, out var exported))
        {
            context.YieldColumns[key] = exported = new(names, StringComparer.OrdinalIgnoreCase);
            context.InferredUnionSlots[key] = sourceArm;
        }
        else if (context.InferredUnionSlots.TryGetValue(key, out int currentArm) && sourceArm < currentArm)
        {
            exported.Clear();
            exported.UnionWith(names);
            context.InferredUnionSlots[key] = sourceArm;
        }
        if (!_fallbackSchemas.TryGetValue(key, out var schema))
            _fallbackSchemas[key] = schema = new(() => exported, () => ResolveInferredNames(context, key));
        if (context.InferredUnionSlots.GetValueOrDefault(key) == sourceArm)
            exported.UnionWith(names);
        // Use this invocation's own sparse fields while its arm supplies the names.
        // If an earlier arm wins, its exported names replace them by position.
        var rowSchema = new PositionalYieldSchema(
            () => context.InferredUnionSlots.GetValueOrDefault(key) == sourceArm ? names : schema.Columns,
            schema.ResolveNames);
        var ordinal = _outputColumnNames.ToList().IndexOf(key);
        foreach (var row in rows)
        {
            var cells = row.CurrentProjectionRow!;
            var fields = (IReadOnlyDictionary<string, object?>)cells[ordinal];
            cells[ordinal] = new PositionalYieldRow(rowSchema, names.Select(name => fields.GetValueOrDefault(name)).ToArray());
        }
    }

    private void ResolveInferredNames(ExecutionContext context, string key)
    {
        if (!context.InferredUnionSlots.ContainsKey(key) || _outerExhausted) return;
        // Future matches can depend on earlier writes from either UNION arm.
        if (_innerQueryWrites)
        {
            while (context.InferredUnionSlots.ContainsKey(key) && BufferNext(context)) { }
            return;
        }
        var saved = context.CaptureState();
        try
        {
            while (context.InferredUnionSlots.ContainsKey(key) && ReadOuterInput(context, true, out var projected) is { } input)
            {
                if (projected!.IsConditional)
                {
                    _pendingInvocations.Enqueue((projected, null));
                    continue;
                }
                var invocation = CreateInvocation(context, input);
                _pendingInvocations.Enqueue((projected, invocation));
                invocation.Context.SchemaArmLimit = context.InferredUnionSlots[key] + 1;
                invocation.Context.RequestedYieldWidths = ExportedWildcards.Select(slot => slot.VariableName)
                    .Where(context.InferredUnionSlots.ContainsKey).ToDictionary(name => name, name => _invocationWidths[name].Width);
                invocation.Plan.TryPrepareYieldSchema(invocation.Context, ulong.MaxValue);
                invocation.Context.RequestedYieldWidths = null;
                foreach (var slot in ExportedWildcards)
                {
                    var name = slot.VariableName;
                    int sourceArm = invocation.Context.InferredUnionSlots.GetValueOrDefault(name);
                    if (context.InferredUnionSlots.TryGetValue(name, out int currentArm) && sourceArm <= currentArm &&
                        invocation.Context.YieldColumns.TryGetValue(name, out var fields))
                        ExportYieldColumns(context, slot, fields, sourceArm, []);
                }
            }
        }
        finally { context.RestoreState(saved); }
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

// Start even a branch whose first operator is a graph scan or write in its own scope.
internal sealed class PhysicalCallBranch(PhysicalOperator child, ExecutionState input, uint id)
    : PhysicalOperator(child.OperatorType, child, id)
{
    internal override int UnionArmCount => child.UnionArmCount;
    private bool _started;
    private ExecutionState? _resume;

    private void Start(ExecutionContext context)
    {
        if (_started) return;
        context.RestoreState(input);
        _started = true;
    }

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        Start(context);
        bool prepared = child.TryPrepareYieldSchema(context, rowLimit);
        _resume = context.CaptureState();
        return prepared;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        Start(context);
        if (_resume != null)
        {
            context.RestoreState(_resume);
            _resume = null;
        }
        return child.GetNextTuple(context);
    }
}
