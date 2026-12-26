using System.Runtime.InteropServices;

namespace FlexGet.Api.Execution
{
    /// <summary>Local-filesystem ownership. Never unlink the lock file: its open handle is the lock.</summary>
    internal sealed class ExecutionLedgerOwnership : IDisposable
    {
        private readonly FileStream handle;
        private readonly object gate = new();
        private int users;
        private bool stopping, disposed;

        private ExecutionLedgerOwnership(FileStream handle) => this.handle = handle;
        internal bool IsStopping { get { lock (gate) return stopping; } }

        /// <summary>
        /// What the previous owner left in the lock file (OV1.9, diagnostics only): first-owner,
        /// previous-clean (it released), previous-abandoned (it ended without releasing, as a
        /// killed process does) or previous-unknown. The open handle alone is the lock; the text
        /// in the file decides nothing.
        /// </summary>
        internal string Previous { get; private set; } = "previous-unknown";
        internal long AcquiredMilliseconds { get; private set; }

        private const string Running = "running", Released = "released";

        private static string ReadPrevious(FileStream stream)
        {
            try
            {
                var buffer = new byte[128];
                stream.Position = 0;
                var read = stream.Read(buffer, 0, buffer.Length);
                var text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                return read == 0 ? "first-owner" : text.StartsWith(Released, StringComparison.Ordinal) ? "previous-clean"
                    : text.StartsWith(Running, StringComparison.Ordinal) ? "previous-abandoned" : "previous-unknown";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return "previous-unknown"; }
        }

        private static void Mark(FileStream stream, string state)
        {
            try
            {
                var text = System.Text.Encoding.ASCII.GetBytes($"{state} {Environment.ProcessId} {DateTime.UtcNow.Ticks}\n");
                stream.Position = 0;
                stream.SetLength(0);
                stream.Write(text, 0, text.Length);
                stream.Flush();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException) { }
        }

        internal static string CanonicalPath(string path, int depth = 0)
        {
            if (depth > 40) throw new IOException("Execution ledger link resolution failed.");
            path = Path.GetFullPath(path);
            var root = Path.GetPathRoot(path)!;
            var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                FileSystemInfo item = i == parts.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
                if (item.LinkTarget is not null)
                {
                    var target = item.ResolveLinkTarget(true) ?? throw new IOException("Execution ledger link resolution failed.");
                    return CanonicalPath(Path.Combine(new[] { target.FullName }.Concat(parts.Skip(i + 1)).ToArray()), depth + 1);
                }
            }
            return current;
        }

        internal static ExecutionLedgerOwnership Acquire(string ledgerPath)
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Execution ledger ownership requires Windows or Linux.");
            FileStream? stream = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var lockPath = ledgerPath + ".owner.lock";
                if (new FileInfo(lockPath).LinkTarget is not null) throw new IOException("Ledger lock links are unsupported.");
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite,
                    Share = OperatingSystem.IsWindows() ? FileShare.None : FileShare.ReadWrite };
                if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                stream = new FileStream(lockPath, options);
                // flock is tied to this open file description, not to a PID or a thread.
                if (OperatingSystem.IsLinux() && Flock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), 2 | 4) != 0)
                    throw new IOException("Execution ledger ownership unavailable.");
                // Owned from here. What follows is diagnosis only and cannot fail the acquisition.
                var previous = ReadPrevious(stream);
                Mark(stream, Running);
                var owned = new ExecutionLedgerOwnership(stream) { Previous = previous, AcquiredMilliseconds = watch.ElapsedMilliseconds };
                Observability.OperationalTelemetry.OwnershipDuration.Record(watch.Elapsed.TotalSeconds,
                    Observability.OperationalTelemetry.Tag("flexget.lock", "acquired"));
                Observability.OperationalTelemetry.Ownership.Add(1, Observability.OperationalTelemetry.Tag("flexget.lock", "acquired"));
                Observability.OperationalTelemetry.Ownership.Add(1, Observability.OperationalTelemetry.Tag("flexget.lock", previous));
                return owned;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                stream?.Dispose();
                Observability.OperationalTelemetry.OwnershipDuration.Record(watch.Elapsed.TotalSeconds,
                    Observability.OperationalTelemetry.Tag("flexget.lock", "unavailable"));
                Observability.OperationalTelemetry.Ownership.Add(1, Observability.OperationalTelemetry.Tag("flexget.lock", "unavailable"));
                throw new ExecutionProblem("execution-ledger-ownership-unavailable", 503);
            }
        }

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(int descriptor, int operation);

        internal IDisposable Enter(bool execution)
        {
            lock (gate)
            {
                AssertOwned();
                if (execution && stopping) throw new ExecutionProblem("execution-ledger-stopping", 503);
                users++;
                return new Scope(this);
            }
        }

        internal void AssertOwned()
        {
            lock (gate)
                if (disposed || handle.SafeFileHandle.IsClosed || handle.SafeFileHandle.IsInvalid)
                    throw new ExecutionProblem("execution-ledger-ownership-unavailable", 503);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                stopping = true;
                var waited = System.Diagnostics.Stopwatch.StartNew();
                // HostOptions.ShutdownTimeout bounds hosted-service stopping, not synchronous
                // DI disposal. Do not turn this wait into a timeout: an admitted execution may
                // ignore cancellation and still use the ledger or perform external effects.
                // Retaining only this handle while disposing the rest of its DI scope is also
                // unsafe. A hard deadline requires an external process-supervision boundary.
                while (users != 0) Monitor.Wait(gate);
                if (disposed) return;
                disposed = true;
                // The next owner can tell a release from an abandonment. The handle is the lock.
                Mark(handle, Released);
                handle.Dispose();
                Observability.OperationalTelemetry.OwnershipDuration.Record(waited.Elapsed.TotalSeconds,
                    Observability.OperationalTelemetry.Tag("flexget.lock", "released"));
                Observability.OperationalTelemetry.Ownership.Add(1, Observability.OperationalTelemetry.Tag("flexget.lock", "released"));
            }
        }

        private sealed class Scope(ExecutionLedgerOwnership owner) : IDisposable
        {
            private ExecutionLedgerOwnership? current = owner;
            public void Dispose()
            {
                var value = Interlocked.Exchange(ref current, null);
                if (value is null) return;
                lock (value.gate) { value.users--; Monitor.PulseAll(value.gate); }
            }
        }
    }
}
