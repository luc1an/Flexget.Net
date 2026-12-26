using System.Collections.Concurrent;

namespace FlexGet.Api.Recovery;

/// <summary>
/// Evidence read once within one coherent read operation (one readiness assessment, one
/// factual read, one coordinated reassessment pass) and reused by the baseline applicability
/// checks of that operation only. It is never stored beyond the operation and never shared
/// between operations, so it is not an admissibility cache: every entry is keyed by its own
/// source identity (path, size and modification time), configuration, owner and native
/// evidence revision, and applicability is still decided afresh for each baseline. Writers
/// (preview, confirmation, external evidence) never consult it.
/// </summary>
internal sealed class HistoricalSnapshot
{
    private static readonly AsyncLocal<HistoricalSnapshot?> ambient = new();
    private readonly ConcurrentDictionary<string, object> values = new(StringComparer.Ordinal);
    // Every content identity computed in this operation, by path (S9.1 Stage 8 final R1). A path
    // seen with two identities changed during the operation, even when it was restored after.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> observed = new(StringComparer.Ordinal);

    /// <summary>Whether an operation scope is open here.</summary>
    internal static bool Active => ambient.Value is not null;

    /// <summary>Opens a scope for the current operation; a nested open joins the outer one.</summary>
    internal static IDisposable Open()
    {
        if (ambient.Value is not null) return Joined.Instance;
        ambient.Value = new HistoricalSnapshot();
        return new Scope();
    }

    /// <summary>Loads through the open scope, or loads directly when none is open. Failures are not kept.</summary>
    internal static T Reuse<T>(bool enabled, string key, Func<T> load) where T : notnull
    {
        if (!enabled || ambient.Value is not { } snapshot) return load();
        if (snapshot.values.TryGetValue(key, out var found)) { HistoricalWork.Add(HistoricalWorkKind.SnapshotReuse); return (T)found; }
        var value = load();
        snapshot.values[key] = value;
        return value;
    }

    /// <summary>
    /// The identity of a source by its contents (S9.1 Stage 6, TD3): never path, size or
    /// modification time alone. What is then read under this key is checked against it.
    /// </summary>
    internal static string ContentKey(string path)
    {
        string key;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            key = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        Observe(path, key);
        HistoricalWork.Add(HistoricalWorkKind.ContentHash);
        return key;
    }

    /// <summary>Records a content identity read in the open operation; nothing when none is open.</summary>
    internal static void Observe(string path, string key)
    {
        if (ambient.Value is { } snapshot)
            snapshot.observed.GetOrAdd(Path.GetFullPath(path), _ => new(StringComparer.Ordinal)).TryAdd(key, 0);
    }

    /// <summary>
    /// The content identities computed in the open operation, by full path. Empty when no
    /// operation is open.
    /// </summary>
    internal static IReadOnlyDictionary<string, string[]> ObservedContent() => ambient.Value is { } snapshot
        ? snapshot.observed.ToDictionary(p => p.Key, p => p.Value.Keys.Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal)
        : new Dictionary<string, string[]>();

    private sealed class Scope : IDisposable { public void Dispose() => ambient.Value = null; }
    private sealed class Joined : IDisposable { internal static readonly Joined Instance = new(); public void Dispose() { } }
}
