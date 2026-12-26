using System.Security.Cryptography;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;

namespace FlexGet.Api.Recovery;

/// <summary>
/// What a historical assessment is assembled from, by identity: the configuration and the
/// Python source by content (never path, size or modification time), the owner's native
/// evidence revision, every material historical reference revision, and the store identities
/// (state installation, state, recorded ledger, and the ledger actually open). Ordinary activity
/// moves the evidence revision only while it happens; it records no material reference revision.
/// </summary>
internal sealed record AssessmentIdentity(string? Configuration, string? Source, long Revision, string[] References,
    string? Installation, string? StateId, string? RecordedLedger, string? Ledger)
{
    /// <summary>Which inputs differ, by name only; never a value.</summary>
    internal string[] Differences(AssessmentIdentity other)
    {
        var changed = new List<string>();
        if (Configuration != other.Configuration) changed.Add("configuration");
        if (Source != other.Source) changed.Add("python-source");
        if (Revision != other.Revision) changed.Add("native-evidence");
        if (!References.SequenceEqual(other.References)) changed.Add("historical-references");
        if (Installation != other.Installation || StateId != other.StateId || RecordedLedger != other.RecordedLedger || Ledger != other.Ledger)
            changed.Add("store-identity");
        return [.. changed];
    }
}

/// <summary>
/// The consistency boundary of one historical management reading: the
/// identities of every input, read before and again after the assessment. An assessment during
/// which any of them moved is a temporary refusal. It writes nothing and keeps nothing.
/// </summary>
internal sealed class HistoricalAssessmentBoundary(ImportedSources sources, NativeStateStore state, IExecutionHistoryStore history)
{
    /// <summary>The digest of the configuration bytes in force, or null when it cannot be read.</summary>
    internal string? ConfigurationDigest(CancellationToken cancellation = default) => Configuration(cancellation)?.Digest;

    /// <summary>One bounded configuration read and exact digest; oversized input is unavailable.</summary>
    internal (byte[]? Bytes, string Digest, string Path)? Configuration(CancellationToken cancellation = default)
    {
        try
        {
            using var lease = sources.Acquire();
            if (lease.ConfigurationPath is not { } path) return null;
            var bytes = ImportedSources.ReadConfigurationBytes(path, cancellation);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            HistoricalSnapshot.Observe(path, "sha256:" + digest);
            return (bytes, digest, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    /// <summary>The identities of every input now.</summary>
    internal AssessmentIdentity Identity(string owner, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string? source = null;
        try
        {
            using var lease = sources.Acquire();
            source = lease.DatabasePath is { } database && File.Exists(database) ? HistoricalSnapshot.ContentKey(database) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { source = "unreadable"; }
        var identity = state.Identity();
        return new(ConfigurationDigest(cancellation), source, state.ReadEvidenceRevision(owner, cancellation),
            [.. state.ReferenceSequences(owner).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + ":" + r.Value)],
            identity?.Installation, identity?.StateId, identity?.LedgerId, (history as IReleaseLedger)?.ReleaseLedgerId);
    }

    /// <summary>
    /// The inputs that moved between two identities, and every path read inside the open
    /// operation with more than one content identity: a change that was restored before the
    /// second identity was read is still a change the assessment may have read.
    /// </summary>
    internal static string[] Changed(AssessmentIdentity before, AssessmentIdentity after)
    {
        var changed = before.Differences(after).ToList();
        if (HistoricalSnapshot.ObservedContent().Values.Any(keys => keys.Length > 1)) changed.Add("content-read-during-change");
        return [.. changed.Distinct(StringComparer.Ordinal)];
    }
}
