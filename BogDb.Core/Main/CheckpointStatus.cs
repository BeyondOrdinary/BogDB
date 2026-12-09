namespace BogDb.Core.Main;

/// <summary>Checkpoint state for this open database. Timestamps are UTC.</summary>
/// <param name="IsPending">Whether a persisted snapshot is outstanding.</param>
/// <param name="LastError">Message from the last failed checkpoint, cleared by a successful checkpoint.</param>
/// <param name="LastSucceededUtc">Time of the last successful checkpoint on this handle, or null before the first.</param>
public sealed record CheckpointStatus(bool IsPending, string? LastError, DateTimeOffset? LastSucceededUtc);
