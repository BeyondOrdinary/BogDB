using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BogDb.Core.Storage
{
    /// <summary>
    /// Manages an exclusive .lock file in the database directory to enforce
    /// single-writer ownership across processes. The OS automatically releases
    /// the file handle on process crash, so the lock is crash-safe.
    ///
    /// Two files are used:
    ///   .lock      — held by the exclusive writer and contains its ownership token
    ///   .lock.info — readable metadata (PID, timestamp) written after acquiring the lock
    /// </summary>
    public sealed class DatabaseLockManager : IDisposable
    {
        private const string LockFileName = ".lock";
        private const string LockInfoFileName = ".lock.info";

        private FileStream? _lockStream;
        private readonly string _lockFilePath;
        private readonly string _lockInfoFilePath;
        private readonly string _databasePath;
        private bool _disposed;
        private readonly object _gate = new();
        private readonly byte[] _ownership = Guid.NewGuid().ToByteArray();
        private DirectoryStream? _directory;

        // POSIX renameat resolves both names relative to this open directory,
        // even if another process renames or replaces its original pathname.
        private sealed class DirectoryStream : SafeHandleZeroOrMinusOneIsInvalid
        {
            public DirectoryStream() : base(true) { }
            protected override bool ReleaseHandle() => closedir(handle) == 0;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern DirectoryStream opendir(string name);
        [DllImport("libc")]
        private static extern int closedir(IntPtr handle);
        [DllImport("libc")]
        private static extern int dirfd(DirectoryStream directory);
        [DllImport("libc", SetLastError = true)]
        private static extern SafeFileHandle openat(int directory, string name, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int renameat(int fromDirectory, string from, int toDirectory, string to);

        /// <summary>Whether this instance currently holds the write lock.</summary>
        public bool IsLockHeld => _lockStream != null && !_disposed;

        private DatabaseLockManager(string databasePath)
        {
            _databasePath = databasePath;
            _lockFilePath = Path.Combine(databasePath, LockFileName);
            _lockInfoFilePath = Path.Combine(databasePath, LockInfoFileName);
        }

        /// <summary>
        /// Acquires the write lock for the database at <paramref name="databasePath"/>.
        /// Throws <see cref="DatabaseBusyException"/> if another process already holds it.
        /// Returns null (no-op) for in-memory databases.
        /// </summary>
        public static DatabaseLockManager? Acquire(string databasePath) => Acquire(databasePath, databasePath);

        internal static DatabaseLockManager? Acquire(string databasePath, string requestedPath, Action? validateRecovery = null)
        {
            if (string.Equals(databasePath, ":memory:", StringComparison.OrdinalIgnoreCase))
                return null;

            var manager = new DatabaseLockManager(Path.GetFullPath(databasePath));
            manager.AcquireInternal(requestedPath, validateRecovery);
            return manager;
        }

        private void AcquireInternal(string requestedPath, Action? validateRecovery)
        {
            // A legacy export may have no lock file. Avoid creating one on a
            // rejected archive, then revalidate under the exclusive lock.
            if (!File.Exists(_lockFilePath)) validateRecovery?.Invoke();
            Directory.CreateDirectory(_databasePath);

            try
            {
                // Unix needs an exclusive flock. Windows can share reads of the token
                // while denying write and delete access to all other handles.
                _lockStream = new FileStream(
                    _lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
                    bufferSize: 4,
                    FileOptions.None);
            }
            catch (IOException ex)
            {
                // Another process holds the lock — read its metadata for diagnostics
                var (ownerPid, ownerTimestamp) = TryReadLockOwner();
                throw new DatabaseBusyException(requestedPath, ownerPid, ownerTimestamp, ex);
            }

            try
            {
                validateRecovery?.Invoke();
                _lockStream.Write(_ownership);
                _lockStream.Flush();
                if (!OperatingSystem.IsWindows())
                {
                    _directory = opendir(_databasePath);
                    if (_directory.IsInvalid)
                        throw new IOException("Cannot pin the database directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
                    // Verify that the directory opened above contains the file we
                    // actually locked, including when the path changes during Open.
                    if (!HasOwnershipToken(LockFileName))
                        throw new IOException("The database directory changed during open.");
                }
                EnsureDirectoryOwnership();
                WriteLockInfo();
            }
            catch
            {
                _directory?.Dispose();
                _lockStream.Dispose();
                throw;
            }
        }

        private void WriteLockInfo()
        {
            try
            {
                File.WriteAllText(_lockInfoFilePath,
                    Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n" +
                    DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\n");
            }
            catch (IOException) { } // Owner diagnostics are best effort.
            catch (UnauthorizedAccessException) { }
        }

        internal void EnsureDirectoryOwnership()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!OwnsDirectoryPath())
                    throw new IOException("The database directory has been moved or replaced.");
            }
        }

        private bool OwnsDirectoryPath()
        {
            try { return HasOwnershipToken(_lockFilePath); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private bool HasOwnershipToken(string path)
        {
            // A native read-only open does not take another flock on Unix. With a
            // relative name openat checks the pinned directory, with an absolute
            // name it checks where subsequent pathname-based I/O would go.
            using var file = _directory == null
                ? File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                : openat(dirfd(_directory), path, 0);
            if (file.IsInvalid) return false;
            Span<byte> token = stackalloc byte[16];
            return RandomAccess.Read(file, token, 0) == token.Length && token.SequenceEqual(_ownership);
        }

        internal void PublishSequenceCheckpoint(string temp, string destination)
        {
            lock (_gate)
            {
                EnsureDirectoryOwnership();
                if (_directory == null)
                {
                    // Windows denies renaming the database while its exclusive lock file is open.
                    File.Move(temp, destination, overwrite: true);
                    return;
                }
                int fd = dirfd(_directory);
                if (renameat(fd, Path.GetFileName(temp), fd, Path.GetFileName(destination)) != 0)
                    throw new IOException("Cannot publish the sequence checkpoint in the locked database directory.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }

        /// <summary>
        /// Attempts to read the PID and timestamp from the lock info file.
        /// Returns (-1, null) if the file can't be read.
        /// </summary>
        private (int pid, DateTimeOffset? timestamp) TryReadLockOwner()
        {
            try
            {
                if (!File.Exists(_lockInfoFilePath))
                    return (-1, null);

                var lines = File.ReadAllLines(_lockInfoFilePath);

                int pid = -1;
                DateTimeOffset? ts = null;

                if (lines.Length > 0 && int.TryParse(lines[0].Trim(), out var parsedPid))
                    pid = parsedPid;

                if (lines.Length > 1 && DateTimeOffset.TryParse(lines[1].Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var parsedTs))
                    ts = parsedTs;

                return (pid, ts);
            }
            catch
            {
                return (-1, null);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;

                bool ownsPath = OwnsDirectoryPath();
                if (ownsPath) TryDeleteFile(_lockInfoFilePath);
                _lockStream?.Dispose();
                _lockStream = null;
                _directory?.Dispose();
                // Keep the lock file: deleting it after releasing its handle could
                // unlink a new writer's lock, allowing a third writer into the database.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // File deletion is best-effort
            }
        }
    }
}
