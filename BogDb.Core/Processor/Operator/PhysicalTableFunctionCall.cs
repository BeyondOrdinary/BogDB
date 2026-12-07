using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Common;
using BogDb.Core.Extension;
using BogDb.Core.GraphDataScience;
using BogDb.Core.Processor;
using BogDb.Core.Processor.Operator.Persistent.Reader.CSV;

namespace BogDb.Core.Processor.Operator;

/// <summary>
/// Physical operator executing CALL fn() YIELD * and LOAD FROM extension dispatch.
///
/// Dispatch order:
///   1. FunctionRegistry (registered by loaded extensions)
///   2. Built-in GDS algorithms (page_rank, wcc, sssp) — legacy fallback.
///
/// Rows are surfaced one at a time through context.CurrentProjectionRow,
/// exactly like other physical operators (PhysicalProjection, ScanNodeProperty, etc.).
/// Each row is a Dictionary&lt;string, object?&gt; boxed in a single-element object[].
/// </summary>
public class PhysicalTableFunctionCall : PhysicalOperator
{
    private readonly Expression _functionExpression;
    private readonly IReadOnlyList<Expression> _outVariables;
    private readonly FunctionRegistry? _registry;
    private readonly StandaloneTableFunctionRegistry? _standaloneRegistry;

    private ExecutionState? _outerRow;
    private List<Dictionary<string, object?>>? _rows;
    private int _rowIndex = 0;
    private Queue<ExecutionState>? _buffered;
    private HashSet<string>? _explicitColumns;
    private bool _explicitColumnsChecked;

    public PhysicalTableFunctionCall(
        Expression functionExpression,
        IReadOnlyList<Expression> outVariables,
        PhysicalOperator? child,
        uint id,
        FunctionRegistry? registry = null,
        StandaloneTableFunctionRegistry? standaloneRegistry = null)
        : base(PhysicalOperatorType.TABLE_FUNCTION_CALL, id)
    {
        if (child != null) Children.Add(child);
        _functionExpression = functionExpression;
        _outVariables = outVariables;
        _registry = registry;
        _standaloneRegistry = standaloneRegistry;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (_buffered == null)
        {
            if (!ReadNext(context)) return false;
            if (_explicitColumns != null && !_explicitColumnsChecked)
            {
                var requested = _outVariables.OfType<VariableExpression>().Select(v => v.VariableName);
                if (!requested.All(_explicitColumns.Contains))
                {
                    CompleteSchema(context);
                    var absent = requested.FirstOrDefault(name => !_explicitColumns.Contains(name));
                    if (absent != null)
                        throw new InvalidOperationException($"Table function {((BoundFunctionExpression)_functionExpression).FunctionName} has no output column '{absent}'.");
                }
                _explicitColumnsChecked = true;
            }
            return true;
        }
        if (!_buffered.TryDequeue(out var next))
            return false;
        context.RestoreState(next);
        return true;
    }

    // Most consumers can stream. If a column is missing, infer the complete schema by
    // reading ahead once, retaining the resulting rows and their outer bindings.
    private void CompleteSchema(ExecutionContext context)
    {
        var current = context.CaptureState();
        _buffered = new();
        try
        {
            while (ReadNext(context))
                _buffered.Enqueue(context.CaptureState());
        }
        finally { context.RestoreState(current); }
    }

    private bool ReadNext(ExecutionContext context)
    {
        if (_functionExpression is not BoundFunctionExpression boundFunc)
            return false;

        // A leading CALL has one implicit input. A CALL in a pipeline runs for each outer row.
        while (_rows == null || _rowIndex >= _rows.Count)
        {
            if (_outerRow != null)
                context.RestoreState(_outerRow);
            var schemaSlot = _outVariables.FirstOrDefault() as DynamicYieldExpression;
            if (Children.Count == 0 ? _rows != null : !Children[0].GetNextTuple(context))
            {
                if (schemaSlot != null) context.CompleteYieldSources.Remove(schemaSlot.VariableName);
                context.CurrentProjectionRow = null;
                return false;
            }
            if (Children.Count != 0)
                _outerRow = context.CaptureState();
            if (_rows == null && schemaSlot != null && Children.Count != 0)
                context.CompleteYieldSources[schemaSlot.VariableName] = () => CompleteSchema(context);
            _rows = InvokeFunction(boundFunc, context);
            if (_outVariables.FirstOrDefault() is DynamicYieldExpression dynamicYield)
                RegisterYieldColumns(dynamicYield, _rows, context);
            _rowIndex = 0;
        }

        if (_outerRow != null)
            context.RestoreState(_outerRow);
        var dict = _rows[_rowIndex++];
        context.CurrentScalarBindings ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_outVariables.FirstOrDefault() is DynamicYieldExpression slot)
            context.CurrentScalarBindings[slot.VariableName] = new Dictionary<string, object?>(dict, StringComparer.OrdinalIgnoreCase);
        else if (_outVariables.Count == 0)
        {
            foreach (var (key, value) in dict)
                context.CurrentScalarBindings[key] = value;
        }
        else
        {
            foreach (var variable in _outVariables.OfType<VariableExpression>())
            {
                dict.TryGetValue(variable.VariableName, out var value);
                context.CurrentScalarBindings[variable.HasAlias() ? variable.GetAlias() : variable.VariableName] = value;
            }
        }

        // Flatten the dictionary into an object[] keyed by out-variable position,
        // or as a single-element array with the dict for GetAsDictionary() support.
        context.CurrentProjectionRow = new object[] { dict! };
        return true;
    }

    private static void RegisterYieldColumns(DynamicYieldExpression slot,
        List<Dictionary<string, object?>> rows, ExecutionContext context)
    {
        if (!context.YieldColumns.TryGetValue(slot.VariableName, out var columns))
            context.YieldColumns[slot.VariableName] = columns = new(StringComparer.OrdinalIgnoreCase);
        foreach (var key in rows.SelectMany(row => row.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (slot.ConflictingNames.Contains(key) || slot.OuterNames.Any(outer => outer.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                (context.YieldColumns.TryGetValue(outer, out var previous) && previous.Contains(key))))
                throw new InvalidOperationException($"Variable {key} already exists in scope.");
            columns.Add(key);
        }
    }

    // ── Function dispatch ─────────────────────────────────────────────────────

    private List<Dictionary<string, object?>> InvokeFunction(BoundFunctionExpression boundFunc, ExecutionContext context)
    {
        var functionName = boundFunc.FunctionName.ToLowerInvariant();
        var args = ExtractArguments(boundFunc.Arguments, context);
        Extension.TableFunctionRuntimeContext.Set(context.Database, context.Transaction);

        try
        {
            if (functionName == "load_from")
                return InvokeLoadFrom(args, context);

            // 1. Extension registry — highest priority
            if (_standaloneRegistry != null && _standaloneRegistry.TryGet(functionName, out var standaloneFn))
            {
                return InvokeRegistered(standaloneFn, args);
            }

            if (_registry != null && _registry.TryGet(functionName, out var fn))
            {
                return InvokeRegistered(fn, args);
            }

            // 2. Built-in graph algorithms (pagerank, wcc, k_hop, variable_length_path, ...).
            // This used to run mock computations on empty input and return no rows, so
            // `CALL pagerank() YIELD node, rank RETURN ...` was always empty. Only the
            // `CALL algo() YIELD *` shortcut in BogConnection reached the real algorithms.
            var algorithm = functionName == "page_rank" ? "pagerank" : functionName;
            if (GdsRegistry.IsGdsFunction(algorithm))
            {
                var database = context.Database
                    ?? throw new InvalidOperationException($"{algorithm} needs a database to run on.");
                var call = new PhysicalGdsCall(database, algorithm,
                    GdsCallArguments.Parse(algorithm, args), context.Transaction);
                var rows = new List<Dictionary<string, object?>>();
                while (call.Next(out var row))
                    rows.Add(row);
                return rows;
            }

            // Kùzu parity: an unknown table function is an error, not an empty result.
            throw new InvalidOperationException($"function {functionName.ToUpperInvariant()} does not exist.");
        }
        finally
        {
            Extension.TableFunctionRuntimeContext.Clear();
        }
    }

    private List<Dictionary<string, object?>> InvokeRegistered(ITableFunction function, IReadOnlyList<object?> args)
    {
        var rows = function.Invoke(args).ToList();
        if (rows.Count == 0 || function.Schema != null || _outVariables.Count == 0 ||
            _outVariables[0] is DynamicYieldExpression)
            return rows;

        _explicitColumns ??= new(StringComparer.OrdinalIgnoreCase);
        _explicitColumns.UnionWith(rows.SelectMany(row => row.Keys));
        return rows.Select(row => new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    private List<Dictionary<string, object?>> InvokeLoadFrom(
        IReadOnlyList<object?> args,
        ExecutionContext context)
    {
        if (args.Count == 0 || args[0] is not string source || string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("LOAD FROM requires a string source argument.");

        if (IsCsvSource(source))
            return InvokeLoadFromCsv(source, args.Skip(1).ToList(), context);
        if (IsAttachedSource(source))
            return InvokeLoadFromAttached(source, context);

        var targetFunctionName = ResolveLoadFromFunctionName(source);

        if (_standaloneRegistry != null && _standaloneRegistry.TryGet(targetFunctionName, out var standaloneFn))
            return standaloneFn.Invoke(new object?[] { source }).ToList();

        if (_registry != null && _registry.TryGet(targetFunctionName, out var fn))
            return fn.Invoke(new object?[] { source }).ToList();

        throw new InvalidOperationException(
            $"No table function '{targetFunctionName}' registered. Load the appropriate extension first.");
    }

    private List<Dictionary<string, object?>> InvokeLoadFromAttached(string source, ExecutionContext context)
    {
        var database = context.Database
            ?? throw new InvalidOperationException("Attached LOAD FROM requires database context.");
        var payload = source["attached:".Length..];
        var pipeIndex = payload.IndexOf('|');
        var alias = pipeIndex >= 0 ? payload[..pipeIndex] : payload;
        var tableName = pipeIndex >= 0 ? payload[(pipeIndex + 1)..] : null;

        if (!database.TryGetAttachedDatabase(alias, out var attachedDatabase))
            throw new InvalidOperationException($"Attached database '{alias}' is not registered.");
        if (!database.TryResolveStorageExtension(attachedDatabase.DbType, out var storageExtension))
            throw new InvalidOperationException($"No storage extension is available for attached database type '{attachedDatabase.DbType}'.");

        return storageExtension.Scan(attachedDatabase, string.IsNullOrWhiteSpace(tableName) ? null : tableName).ToList();
    }

    private static bool IsAttachedSource(string source)
        => source.StartsWith("attached:", StringComparison.OrdinalIgnoreCase);

    private static string ResolveLoadFromFunctionName(string source)
    {
        if (IsDuckDbSource(source))
            return "scan_duckdb";
        if (IsSqliteSource(source))
            return "scan_sqlite";
        return "scan_json_array";
    }

    private static bool IsDuckDbSource(string source)
    {
        var dbPath = source.Contains('|') ? source[..source.LastIndexOf('|')] : source;
        var extension = Path.GetExtension(dbPath);
        return extension.Equals(".duckdb", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ddb", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSqliteSource(string source)
    {
        var dbPath = source.Contains('|') ? source[..source.LastIndexOf('|')] : source;
        var extension = Path.GetExtension(dbPath);
        return extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".db", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCsvSource(string source)
    {
        var path = source.Contains('|') ? source[..source.LastIndexOf('|')] : source;
        return Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);
    }

    private List<Dictionary<string, object?>> InvokeLoadFromCsv(
        string source,
        IReadOnlyList<object?> schemaArgs,
        ExecutionContext context)
    {
        if (schemaArgs.Count % 2 != 0)
            throw new InvalidOperationException("LOAD FROM typed CSV schema must contain name/type pairs.");

        var database = context.Database
            ?? throw new InvalidOperationException("CSV LOAD FROM requires database context.");
        var header = CsvFileAccess.ReadCsvHeader(database, source);
        var typeMap = BuildCsvTypeMap(header, schemaArgs);
        var rows = new List<Dictionary<string, object?>>();

        using var reader = CsvFileAccess.OpenReader(database, source);
        foreach (var cells in reader.ReadAllRows(header.Count))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < header.Count; i++)
            {
                var columnName = header[i];
                var rawValue = i < cells.Length ? cells[i] : null;
                row[columnName] = ParseCsvValue(rawValue, typeMap[columnName]);
            }
            rows.Add(row);
        }

        return rows;
    }

    private static Dictionary<string, LogicalTypeID> BuildCsvTypeMap(
        IReadOnlyList<string> header,
        IReadOnlyList<object?> schemaArgs)
    {
        var typeMap = new Dictionary<string, LogicalTypeID>(StringComparer.Ordinal);
        foreach (var column in header)
            typeMap[column] = LogicalTypeID.STRING;

        for (var i = 0; i < schemaArgs.Count; i += 2)
        {
            if (schemaArgs[i] is not string columnName || schemaArgs[i + 1] is not string typeName)
                throw new InvalidOperationException("LOAD FROM typed CSV schema must contain string name/type pairs.");
            if (!typeMap.ContainsKey(columnName))
                throw new InvalidOperationException($"CSV source does not contain declared column '{columnName}'.");
            if (!Enum.TryParse<LogicalTypeID>(typeName, ignoreCase: true, out var typeId))
                throw new InvalidOperationException($"Unsupported LOAD FROM type: {typeName}");
            typeMap[columnName] = typeId;
        }

        return typeMap;
    }

    private static object? ParseCsvValue(string? rawValue, LogicalTypeID typeId)
    {
        if (string.IsNullOrEmpty(rawValue))
            return DBNull.Value;

        return typeId switch
        {
            LogicalTypeID.INT64 => long.Parse(rawValue, CultureInfo.InvariantCulture),
            LogicalTypeID.INT32 => int.Parse(rawValue, CultureInfo.InvariantCulture),
            LogicalTypeID.DOUBLE => double.Parse(rawValue, CultureInfo.InvariantCulture),
            LogicalTypeID.FLOAT => float.Parse(rawValue, CultureInfo.InvariantCulture),
            LogicalTypeID.BOOL => bool.Parse(rawValue),
            _ => rawValue
        };
    }

    // ── Argument extraction ───────────────────────────────────────────────────

    private static IReadOnlyList<object?> ExtractArguments(
        IReadOnlyList<Expression> expressions,
        ExecutionContext context)
    {
        var result = new List<object?>(expressions.Count);
        foreach (var expr in expressions)
        {
            var value = ExpressionExecutionHelper.Evaluate(expr, context);
            result.Add(expr.HasAlias()
                ? new NamedFunctionArgument(expr.GetAlias(), value)
                : value);
        }
        return result;
    }
}
