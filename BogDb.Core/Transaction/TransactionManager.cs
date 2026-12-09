using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Core.Storage.Store;

namespace BogDb.Core.Transaction
{
    public class TransactionManagerException : Exception
    {
        public TransactionManagerException(string message) : base(message) { }
    }

    public class TransactionManager
    {
        private readonly object _mtxForSerializingPublicFunctionCalls = new object();
        private readonly object _mtxForStartingNewTransactions = new object();

        private ulong _lastTransactionID;
        private ulong _lastTimestamp;
        private readonly List<Transaction> _activeTransactions = new List<Transaction>();
        private readonly ulong _checkpointWaitTimeoutInMicros = 5000000; // 5s BogDb default
        private readonly StorageManager _storageManager;

        private readonly Action<Transaction>? _discardRecoveryArtifacts;

        private readonly Action? _prepareNextWriter;
        private readonly Func<long> _getDurableGraphOffset;

        public TransactionManager(StorageManager storageManager) : this(storageManager, null) { }

        internal TransactionManager(StorageManager storageManager, Action<Transaction>? discardRecoveryArtifacts, Action? prepareNextWriter = null, Func<long>? getDurableGraphOffset = null)
        {
            _storageManager = storageManager;
            _discardRecoveryArtifacts = discardRecoveryArtifacts;
            _prepareNextWriter = prepareNextWriter;
            _getDurableGraphOffset = getDurableGraphOffset ?? storageManager.GetGraphLogFileSize;
            _lastTransactionID = Transaction.START_TRANSACTION_ID;
            _lastTimestamp = 1;
            // Writable recovery retains committed WAL until the next checkpoint.
            if (storageManager.GetWAL().GetFileSize() != 0)
                _checkpointStatus = new(true, null, null);
        }

        internal const string ReopenMessage = "A schema change failed to commit. The database must be reopened before further use.";
        private volatile Exception? _schemaFailure;
        internal bool MustReopen => _schemaFailure != null;
        internal void ThrowIfFaulted()
        {
            if (_schemaFailure is { } failure) throw new InvalidOperationException(ReopenMessage, failure);
        }

        public Transaction BeginTransaction(ClientContext clientContext, TransactionType type)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                lock (_mtxForStartingNewTransactions)
                {
                    ThrowIfFaulted();
                    switch (type)
                    {
                        case TransactionType.READ_ONLY:
                        {
                            var transaction = new Transaction(type, ++_lastTransactionID, _publishedTimestamp);
                            _activeTransactions.Add(transaction);
                            return transaction;
                        }
                        case TransactionType.RECOVERY:
                        case TransactionType.WRITE:
                        {
                            if (HasActiveWriteTransactionNoLock())
                            {
                                throw new TransactionManagerException(
                                    "Cannot start a new write transaction in the system. " +
                                    "Only one write transaction at a time is allowed in the system.");
                            }
                            _prepareNextWriter?.Invoke();
                            var transaction = new Transaction(type, ++_lastTransactionID, _lastTimestamp);
                            _activeTransactions.Add(transaction);
                            
                            // Log BEGIN_TRANSACTION to the WAL (C++ parity: wal_replayer.cpp)
                            if (type == TransactionType.WRITE)
                            {
                                transaction.CaptureRecoveryOffsets(_storageManager.GetWAL().GetFileSize(),
                                    checked((ulong)_storageManager.GetGraphLogFileSize()));
                                _storageManager.GetWAL().LogBeginTransaction();
                            }
                            
                            return transaction;
                        }
                        default:
                            throw new TransactionManagerException("Invalid transaction type to begin transaction.");
                    }
                }
            }
        }

        public void Commit(ClientContext clientContext, Transaction transaction)
        {
            if (clientContext?.ActiveTransaction == transaction && !transaction.IsReadOnly())
                clientContext.CommitAndCheckpoint();
            else
                Commit(clientContext, transaction, null);
        }

        internal void Commit(ClientContext clientContext, Transaction transaction, Action? afterCommit)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                using var schema = CompleteSchemaOnExit(transaction);
                EnsureActive(transaction);
                ThrowIfFaulted();
                transaction.ThrowIfRollbackOnly();

                if (transaction.PrepareSequenceDefinition is { } prepare)
                {
                    lock (clientContext.SequenceDefinitionLock)
                    {
                        var publish = prepare();
                        transaction.HasSchemaChanges = publish != null;
                        CommitNoLock(clientContext, transaction);
                        if (publish != null) PublishSchema(publish);
                    }
                }
                else
                {
                    CommitNoLock(clientContext, transaction);
                }
                afterCommit?.Invoke();
            }
        }

        internal void PublishSchema(Action publish)
        {
            try { publish(); }
            catch (Exception error)
            {
                _schemaFailure = error;
                throw;
            }
        }

        private void CommitNoLock(ClientContext clientContext, Transaction transaction)
        {
            if (transaction.IsReadOnly())
            {
                ClearTransactionNoLock(transaction.ID);
                return;
            }
            if (!transaction.IsWriteTransaction() && !transaction.IsRecovery())
                throw new TransactionManagerException("Invalid transaction type to commit.");

            try
            {
                _storageManager.EnsureDirectoryOwnership();
                _storageManager.GetWAL().LogAndFlushCommit(transaction, _getDurableGraphOffset());
            }
            catch (Exception error)
            {
                if (transaction.HasSchemaChanges) _schemaFailure = error;
                transaction.RollbackOnly = true;
                // Remove a marker whose write completed but whose flush failed.
                _discardRecoveryArtifacts?.Invoke(transaction);
                throw;
            }

            if (!_storageManager.IsInMemory && !_checkpointStatus.IsPending)
                _checkpointStatus = _checkpointStatus with { IsPending = true };
            Volatile.Write(ref _lastTimestamp, _lastTimestamp + 1);
            transaction.Commit(_lastTimestamp);
            transaction.CommitVersionedChanges();
            Volatile.Write(ref _publishedTimestamp, transaction.CommitTS);
            ClearTransactionNoLock(transaction.ID);
            if (transaction.ForceCheckpoint) CheckpointNoLock(clientContext);
        }

        public void Rollback(ClientContext clientContext, Transaction transaction)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                using var schema = CompleteSchemaOnExit(transaction);
                EnsureActive(transaction);
                switch (transaction.Type)
                {
                    case TransactionType.READ_ONLY:
                    {
                        ClearTransactionNoLock(transaction.ID);
                        break;
                    }
                    case TransactionType.RECOVERY:
                    case TransactionType.WRITE:
                    {
                        transaction.Rollback();
                        transaction.RollbackVersionedChanges();
                        if (transaction.IsWriteTransaction())
                            _discardRecoveryArtifacts?.Invoke(transaction);
                        ClearTransactionNoLock(transaction.ID);
                        break;
                    }
                    default:
                        throw new TransactionManagerException("Invalid transaction type to rollback.");
                }
            }
        }

        private volatile CheckpointStatus _checkpointStatus = new(false, null, null);
        internal CheckpointStatus CheckpointStatus => _checkpointStatus;

        internal bool TryPersistSnapshot(Action persist, bool afterCommit = false, Func<bool>? isDue = null)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                ThrowIfFaulted();
                if (HasActiveWriteTransactionNoLock())
                    return false;
                try
                {
                    if (isDue != null && !isDue()) return false;
                    persist();
                    _checkpointStatus = new(false, null, DateTimeOffset.UtcNow);
                    return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The commit is durable. Explicit CHECKPOINT still surfaces storage
                    // errors; subsequent commits and close retry the snapshot.
                    _checkpointStatus = new(true, ex.Message, _checkpointStatus.LastSucceededUtc);
                    if (!afterCommit) throw;
                    System.Diagnostics.Trace.TraceWarning($"Checkpoint pending: {ex.Message}");
                    return false;
                }
            }
        }

        public void Checkpoint(ClientContext clientContext)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                CheckpointNoLock(clientContext);
            }
        }

        private void CheckpointNoLock(ClientContext clientContext)
        {
            ThrowIfFaulted();
            // Thread safety isolation wait
            StopNewTransactionsAndWaitUntilAllTransactionsLeave();

            try
            {
                // Emulate Checkpointer write
                var checkpointer = new Checkpointer(_storageManager.IsInMemory);
                checkpointer.WriteCheckpoint(_storageManager);
            }
            finally
            {
                Monitor.Exit(_mtxForStartingNewTransactions);
            }
        }

        private void StopNewTransactionsAndWaitUntilAllTransactionsLeave()
        {
            Monitor.Enter(_mtxForStartingNewTransactions);
            
            ulong numTimesWaited = 0;
            const int THREAD_SLEEP_TIME_WHEN_WAITING_IN_MICROS = 10000;
            
            while (true)
            {
                if (HasNoActiveTransactions()) break;

                numTimesWaited++;
                ulong waitedMicros = numTimesWaited * THREAD_SLEEP_TIME_WHEN_WAITING_IN_MICROS;

                if (waitedMicros > _checkpointWaitTimeoutInMicros)
                {
                    Monitor.Exit(_mtxForStartingNewTransactions);
                    throw new TransactionManagerException(
                        "Timeout waiting for active transactions to leave the system before " +
                        "checkpointing. If you have an open transaction, please close it and try again.");
                }

                Thread.Sleep(TimeSpan.FromTicks(THREAD_SLEEP_TIME_WHEN_WAITING_IN_MICROS * 10)); // 10 ticks = 1 microsecond
            }
        }

        // Registry procedures and live catalog setters have no transaction parameter.
        // Carry the statement owner across those calls, including execution-context hops.
        private readonly AsyncLocal<Transaction?> _statementOwner = new();

        // Read under the catalog mutation lock. A captured execution context may
        // outlive its transaction, in which case a direct catalog API needs a new writer.
        internal Transaction? ActiveStatementOwner =>
            _statementOwner.Value is { } owner && _activeTransactions.Contains(owner) ? owner : null;

        internal IDisposable EnterStatement(Transaction owner)
        {
            var previous = _statementOwner.Value;
            _statementOwner.Value = owner;
            return new StatementScope(_statementOwner, previous);
        }

        private sealed class StatementScope(AsyncLocal<Transaction?> slot, Transaction? previous) : IDisposable
        {
            public void Dispose() => slot.Value = previous;
        }

        // Read during index construction under EnterCatalogMutation's transaction lock.
        internal ulong LastCommittedTimestamp => Volatile.Read(ref _lastTimestamp);
        private ulong _publishedTimestamp = 1;

        internal Transaction CaptureCommittedSnapshot() =>
            new(TransactionType.READ_ONLY, 0, Volatile.Read(ref _publishedTimestamp));

        internal void PublishIndexIfCurrent(Transaction snapshot, Action publish)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
                if (snapshot.IsReadOnly() && snapshot.StartTS == _lastTimestamp && !HasActiveWriteTransactionNoLock())
                    publish();
        }

        internal Transaction StatementSnapshot => _statementOwner.Value is { CommitTS: 0 } tx ? tx : CaptureCommittedSnapshot();

        // The single writer owns the schema until commit (including its required snapshot)
        // or rollback. Readers hold a shared lease for one operation, never for an idle transaction.
        private Transaction? _schemaWriter;
        private int _schemaReaders;
        private readonly ThreadLocal<bool> _readingSchema = new();
        internal bool SchemaWriterPending => Volatile.Read(ref _schemaWriter) != null;

        internal void BeginSchemaChange(Transaction owner)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                ThrowIfFaulted();
                EnsureActive(owner);
                if (_schemaWriter == owner) return;
                if (_readingSchema.Value)
                    throw new InvalidOperationException("Cannot start DDL from inside a running read operation.");
                _schemaWriter = owner;
                while (_schemaReaders != 0)
                    Monitor.Wait(_mtxForSerializingPublicFunctionCalls);
            }
        }

        internal IDisposable? ReadCatalog() => ReadSchema(_statementOwner.Value);

        internal IDisposable? ReadSchema(Transaction? owner)
        {
            ThrowIfFaulted();
            if (_readingSchema.Value) return null;
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                if (_schemaWriter != null && _schemaWriter == owner) return null;
                while (_schemaWriter != null)
                {
                    Monitor.Wait(_mtxForSerializingPublicFunctionCalls);
                    ThrowIfFaulted();
                }
                ThrowIfFaulted();
                _schemaReaders++;
                _readingSchema.Value = true;
                return new SchemaRead(this);
            }
        }

        private sealed class SchemaRead(TransactionManager manager) : IDisposable
        {
            public void Dispose()
            {
                lock (manager._mtxForSerializingPublicFunctionCalls)
                {
                    manager._readingSchema.Value = false;
                    if (--manager._schemaReaders == 0)
                        Monitor.PulseAll(manager._mtxForSerializingPublicFunctionCalls);
                }
            }
        }

        private IDisposable? CompleteSchemaOnExit(Transaction transaction) =>
            _schemaWriter == transaction ? new SchemaCompletion(this, EnterStatement(transaction)) : null;

        private sealed class SchemaCompletion(TransactionManager manager, IDisposable ownerScope) : IDisposable
        {
            public void Dispose()
            {
                ownerScope.Dispose();
                manager._schemaWriter = null;
                Monitor.PulseAll(manager._mtxForSerializingPublicFunctionCalls);
            }
        }

        internal Transaction[] GetOlderReaderSnapshots()
        {
            lock (_mtxForSerializingPublicFunctionCalls)
                return _activeTransactions.Where(tx => tx.IsReadOnly() && tx.StartTS < _lastTimestamp)
                    .DistinctBy(tx => tx.StartTS).ToArray();
        }

        internal IDisposable EnterCatalogMutation()
        {
            Monitor.Enter(_mtxForSerializingPublicFunctionCalls);
            try
            {
                ThrowIfFaulted();
                var owner = ActiveStatementOwner;
                owner?.GuardCatalogMutation();
                var writer = _activeTransactions.FirstOrDefault(tx => !tx.IsReadOnly());
                if (writer != null && writer != owner)
                    throw new InvalidOperationException("Cannot change the catalog while another connection has an active write transaction.");
                return new CatalogMutationLock(_mtxForSerializingPublicFunctionCalls);
            }
            catch
            {
                Monitor.Exit(_mtxForSerializingPublicFunctionCalls);
                throw;
            }
        }

        private sealed class CatalogMutationLock(object mutex) : IDisposable
        {
            public void Dispose() => Monitor.Exit(mutex);
        }

        private void EnsureActive(Transaction transaction)
        {
            if (!_activeTransactions.Contains(transaction))
                throw new TransactionManagerException("Transaction is no longer active.");
        }

        private bool HasNoActiveTransactions() => _activeTransactions.Count == 0;

        private bool HasActiveWriteTransactionNoLock()
        {
            return _activeTransactions.Any(t => !t.IsReadOnly());
        }

        private readonly Dictionary<(NodeTableData Table, long Offset), (ulong Version, List<Action> Actions)> _retiredPostings = new();

        private readonly Queue<((NodeTableData Table, long Offset) Key, ulong Version)> _retirementOrder = new();

        internal void RetireIndexPosting(NodeTableData table, long offset, ulong version, Action remove)
        {
            // Called by the writer's commit actions while holding the transaction lock.
            var key = (table, offset);
            if (!_retiredPostings.TryGetValue(key, out var pending))
                pending.Actions = new List<Action>();
            if (pending.Version != version)
                _retirementOrder.Enqueue((key, version));
            pending.Actions.Add(remove);
            _retiredPostings[key] = (version, pending.Actions);
        }

        private readonly Queue<(ulong Version, Action Remove)> _retiredIndexVersions = new();

        /// <summary>Release an extension's pre-commit index version after its last reader finishes.
        /// Register from a versioned commit action.</summary>
        public void RetireIndexVersion(Transaction writer, Action remove)
        {
            lock (_mtxForSerializingPublicFunctionCalls)
            {
                EnsureActive(writer);
                if (writer.CommitTS == 0 || !writer.IsWriteTransaction())
                    throw new InvalidOperationException("Index retirement requires a committing writer.");
                _retiredIndexVersions.Enqueue((writer.CommitTS, remove));
            }
        }

        private void ClearTransactionNoLock(ulong transactionID)
        {
            _activeTransactions.RemoveAll(t => t.ID == transactionID);
            if ((_retiredPostings.Count == 0 && _retiredIndexVersions.Count == 0) || HasActiveWriteTransactionNoLock()) return;
            var oldest = _activeTransactions.Count == 0 ? ulong.MaxValue : _activeTransactions.Min(t => t.StartTS);
            while (_retiredIndexVersions.TryPeek(out var revision) && revision.Version <= oldest)
                _retiredIndexVersions.Dequeue().Remove();
            while (_retirementOrder.TryPeek(out var candidate) && candidate.Version <= oldest)
            {
                _retirementOrder.Dequeue();
                var pending = _retiredPostings[candidate.Key];
                if (pending.Version != candidate.Version) continue;
                foreach (var remove in pending.Actions) remove();
                _retiredPostings.Remove(candidate.Key);
            }
        }
    }
}
