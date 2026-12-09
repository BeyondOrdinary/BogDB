namespace BogDb.Core.Processor.Operator;

/// <summary>Retains rows read during correlated wildcard discovery for their ordinary consumer.</summary>
internal sealed class YieldSchemaBuffer(Func<ExecutionContext, bool> read)
{
    private readonly Queue<ExecutionState> _rows = new();
    private bool _exhausted;

    internal static YieldSchemaBuffer? PrepareInput(PhysicalOperator input, ExecutionContext context, ulong rowLimit)
    {
        if (input.TryPrepareYieldSchema(context, rowLimit)) return null;
        var buffer = new YieldSchemaBuffer(input.GetNextTuple);
        buffer.ReadAhead(context, rowLimit);
        return buffer;
    }

    internal void ReadAhead(ExecutionContext context, ulong rowLimit)
    {
        while (!_exhausted && (ulong)_rows.Count < rowLimit)
        {
            if (read(context)) _rows.Enqueue(context.CaptureState());
            else _exhausted = true;
            if (context.HasRequestedYieldColumns) break;
        }
    }

    internal bool ReadNext(ExecutionContext context)
    {
        if (!_rows.TryDequeue(out var row)) return !_exhausted && read(context);
        context.RestoreState(row);
        return true;
    }
}
