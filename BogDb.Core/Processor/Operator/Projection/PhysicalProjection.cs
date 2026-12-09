using System.Collections.Generic;
using BogDb.Core.Binder;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Projection;

public sealed class PhysicalProjection : PhysicalOperator
{
    private readonly IReadOnlyList<BoundProjectionItem> _projectionItems;

    private readonly (string Source, string Target)[] _graphAliases;

    public PhysicalProjection(IReadOnlyList<BoundProjectionItem> projectionItems, PhysicalOperator child, uint id)
        : base(PhysicalOperatorType.PROJECTION, child, id)
    {
        _projectionItems = projectionItems;
        _graphAliases = projectionItems.Where(item => item.Expression is VariableExpression { IsGraphEntity: true } v &&
            v.VariableName != item.ColumnName).Select(item => (((VariableExpression)item.Expression).VariableName, item.ColumnName)).ToArray();
    }

    private YieldSchemaBuffer? _preparedInput;

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        _preparedInput = YieldSchemaBuffer.PrepareInput(Children[0], context, rowLimit);
        return true;
    }

    private bool ReadInput(ExecutionContext context) =>
        _preparedInput?.ReadNext(context) ?? Children[0].GetNextTuple(context);

    private object? EvaluateItem(int i, ExecutionContext context) =>
        TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(_projectionItems[i].Expression, context));

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!ReadInput(context)) return false;
        var values = new object?[_projectionItems.Count];
        for (int i = 0; i < values.Length; i++) values[i] = EvaluateItem(i, context);
        BindRow(context, values);
        return true;
    }

    // Discovery needs imports and inexpensive comparison keys. Keep the original input for
    // every other expression so resuming the row evaluates it once, in its original scope.
    internal override PreparedRow? ReadForDiscovery(ExecutionContext context, IReadOnlyCollection<string> required, bool allowConditional = false)
    {
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in _projectionItems)
            if (required.Contains(item.ColumnName))
                Planner.Planner.CollectReferencedVariables(item.Expression, dependencies, null);

        bool needsCompleteRow = _projectionItems.Any(item =>
            required.Contains(item.ColumnName) && ReadsExternalState(item.Expression, context));
        var input = _preparedInput == null ? Children[0].ReadForDiscovery(context, dependencies, allowConditional && !needsCompleteRow) :
            ReadInput(context) ? new PreparedRow(context.CaptureState(), null) : null;
        if (input == null) return null;

        // If a required import reads external state, evaluate its whole row in normal
        // projection order. Later invocations must see all earlier sequence advances.
        if (needsCompleteRow)
        {
            context.RestoreState(input.Complete());
            var complete = new object?[_projectionItems.Count];
            for (int i = 0; i < complete.Length; i++) complete[i] = EvaluateItem(i, context);
            BindRow(context, complete);
            return new(context.CaptureState(), null);
        }

        var values = new object?[_projectionItems.Count];
        var deferred = new List<int>();
        var deferredNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < values.Length; i++)
        {
            var item = _projectionItems[i];
            if (required.Contains(item.ColumnName) || item.Expression is LiteralExpression ||
                item.Expression is VariableExpression variable and not DynamicYieldField && !input.IsDeferred(variable.VariableName))
                values[i] = EvaluateItem(i, context);
            else
            {
                deferred.Add(i);
                deferredNames.Add(item.ColumnName);
            }
        }
        BindRow(context, values);
        var preview = context.CaptureState();
        return new PreparedRow(preview, deferred.Count == 0 && !input.HasPendingValues ? null : () =>
        {
            if (input.Take() is not { } state) return null;
            context.RestoreState(state);
            foreach (int i in deferred) values[i] = EvaluateItem(i, context);
            BindRow(context, values);
            return context.CaptureState();
        }, deferredNames, input.IsConditional);
    }

    internal static bool ReadsExternalState(Expression expression, ExecutionContext context) => expression switch
    {
        LiteralExpression or VariableExpression or PropertyExpression or NodeExpression or BoundParameterExpression => false,
        BoundComparisonExpression comparison => ReadsExternalState(comparison.Left, context) || ReadsExternalState(comparison.Right, context),
        BoundBooleanExpression boolean => ReadsExternalState(boolean.Left, context) || boolean.Right != null && ReadsExternalState(boolean.Right, context),
        // These forms are evaluated directly in ExpressionExecutionHelper, before scalar dispatch.
        BoundFunctionExpression form when form.FunctionName.ToLowerInvariant() is "case" or "case_simple" or "list_literal" or "struct_literal" =>
            form.Arguments.Any(arg => ReadsExternalState(arg, context)),
        BoundFunctionExpression { IsAggregate: false } function when Function.FunctionDispatcher.IsPure(function.FunctionName) =>
            context.Database?.ScalarFunctionRegistry.Contains(function.FunctionName) == true ||
            function.Arguments.Any(arg => ReadsExternalState(arg, context)),
        _ => true // Scalar functions and subqueries may observe state outside the row.
    };

    internal sealed class PreparedRow(ExecutionState preview, Func<ExecutionState?>? finish,
        IReadOnlySet<string>? deferred = null, bool conditional = false)
    {
        internal PreparedRow After(Action before) => new(preview, () =>
        {
            before();
            return Take();
        }, deferred, conditional);

        internal PreparedRow OnCompleted(Func<ExecutionState, bool> accept, bool mayReject) => new(preview, () =>
        {
            var state = Complete();
            return accept(state) ? state : null;
        }, deferred, mayReject);

        internal ExecutionState Preview => preview;
        internal bool HasPendingValues => finish != null;
        internal bool IsDeferred(string name) => deferred?.Contains(name) == true;
        internal bool IsConditional => conditional;
        private bool _finished;
        private ExecutionState? _completed;

        internal ExecutionState? Take()
        {
            if (!_finished)
            {
                _completed = finish == null ? preview : finish();
                _finished = true;
            }
            return _completed;
        }

        internal ExecutionState Complete() => Take() ?? throw new InvalidOperationException("Expected an admitted input row.");
    }

    internal string ColumnName(int slot) => _projectionItems[slot].ColumnName;

    private void BindRow(ExecutionContext context, object?[] values)
    {
        context.CurrentScalarBindings ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        // All expressions in a projection read the same input bindings.
        for (var i = 0; i < _projectionItems.Count; i++)
            context.CurrentScalarBindings[_projectionItems[i].ColumnName] = values[i];

        context.ProjectGraphAliases(_graphAliases);
        for (var i = 0; i < _projectionItems.Count; i++)
        {
            var item = _projectionItems[i];
            if (item.Expression is VariableExpression { IsGraphEntity: true }) continue;
            context.BindProjectedEntity(item.ColumnName, values[i]);
        }
        context.CurrentProjectionRow = values;
    }
}
