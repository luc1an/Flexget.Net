namespace FlexGet.Api.Recovery;

internal enum HistoricalWorkKind
{
    ConflictInventory, Applicability, Assessment, StateIntegrityCheck, LedgerIntegrityCheck, SourceIntegrityCheck,
    PythonExtraction, FilesystemScan, LedgerRead, ConfigurationRead, SnapshotReuse, ContentHash
}

/// <summary>
/// Counts historical evidence work inside one explicitly opened measurement scope. It is
/// async-local, so parallel operations never share counts, and it records nothing (and
/// changes no behaviour) unless a measurement scope is open.
/// </summary>
internal sealed class HistoricalWork
{
    private static readonly AsyncLocal<HistoricalWork?> current = new();
    private readonly long[] counts = new long[Enum.GetValues<HistoricalWorkKind>().Length];

    internal static void Add(HistoricalWorkKind kind, long amount = 1)
    {
        if (current.Value is { } work) Interlocked.Add(ref work.counts[(int)kind], amount);
    }

    internal long this[HistoricalWorkKind kind] => Interlocked.Read(ref counts[(int)kind]);

    internal static IDisposable Measure(out HistoricalWork work)
    {
        var previous = current.Value;
        work = new HistoricalWork();
        current.Value = work;
        return new Scope(previous);
    }

    internal IReadOnlyDictionary<string, long> Snapshot() =>
        Enum.GetValues<HistoricalWorkKind>().ToDictionary(k => k.ToString(), k => this[k]);

    private sealed class Scope(HistoricalWork? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}
