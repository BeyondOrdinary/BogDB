namespace BogDb.Core.Processor.Operator.Accumulate;

/// <summary>Finish writing query parts before a later scan, filter or limit consumes their rows.</summary>
internal sealed class PhysicalWritePipeline(
    PhysicalOperator result, IReadOnlyList<PhysicalAccumulate> writes, uint id)
    : PhysicalOperator(PhysicalOperatorType.ACCUMULATE, result, id)
{
    private bool _initialized;

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!_initialized)
        {
            var input = context.CaptureState();
            foreach (var write in writes)
            {
                write.Materialize(context);
                context.RestoreState(input);
            }
            _initialized = true;
        }
        return result.GetNextTuple(context);
    }
}
