using Xunit;

namespace BogDb.Tests;

/// <summary>
/// Serializes tests that touch sequence state. nextval/setval/currval keep sequences in a
/// process-wide static dictionary (SequenceFunctions), and some tests clear it with
/// SequenceFunctions.ResetAll(). Run in parallel, a reset in one class can wipe a sequence
/// another class just created (seen as a flaky SHOW_SEQUENCES assertion). Every class that
/// creates, reads or resets sequences belongs in this collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SequenceStateCollection
{
    public const string Name = "Sequence state";
}
