using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.State;
using FlexGet.DecisionPreview;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Simulation;

public sealed partial class RssSimulations
{
    // One request shares native ledger inputs across its bounded task list. No retained cache.
    internal Func<ConfigurationValue, (string, ReadinessSeries?)> NativeHistoryAssessment(string owner, CancellationToken cancellation)
    {
        var inputs = new Lazy<UnifiedInputs>(() => NativeInputs(state!, (ExecutionHistoryStore)ledger!, owner,
            ((ExecutionHistoryStore)ledger!).InstallationAuthority()?.Boundary, null, cancellation));
        return expanded => AssessNativeHistory(expanded, owner, cancellation, inputs);
    }

    /// <summary>Offline projection of the native execution reader. No candidates or external lookups.</summary>
    private (string History, ReadinessSeries? Series) AssessNativeHistory(ConfigurationValue expanded,
        string owner, CancellationToken cancellation, Lazy<UnifiedInputs> inputs)
    {
        cancellation.ThrowIfCancellationRequested();
        var authority = (ledger as ExecutionHistoryStore)?.InstallationAuthority();
        if (authority is not { Authority: ExecutionHistoryStore.NativeAuthority } || authority.Owner != owner || state is null)
            return ("unavailable", null);
        try
        {
            using var lease = sources.Acquire();
            var clock = DateTimeOffset.UtcNow;
            var request = new DecisionPreviewRequest("T1", new(feed: Array.Empty<byte>()), null, clock, "seen-first", preferBestSeriesRelease: true);
            var plan = ConfigurationAdapter.Build(expanded, request, cancellation);
            if (plan.Pipeline.SeriesRules.Count == 0 && plan.Pipeline.EpisodeAcceptance is null &&
                !plan.StateRules.Seen && !plan.StateRules.Movies && !plan.StateRules.RetryFailed)
                return ("not-required", null);
            var identities = NativeIdentities(owner, plan, cancellation);
            if (identities.Rows.Count > 0)
                plan = ConfigurationAdapter.Build(expanded, new DecisionPreviewRequest("T1", request.Input, null, clock, "seen-first", preferBestSeriesRelease: true)
                {
                    SeriesIdentities = identities.Rows.ToDictionary(p => p.Key,
                        p => new LegacySeriesIdentity(p.Value.SeriesId, p.Value.CanonicalName, p.Value.Identification), StringComparer.Ordinal)
                }, cancellation);
            var blockers = new List<string>();
            var snapshot = ReadNativeHistory(plan, [], "", owner, identities, new CandidateParsing(), clock,
                blockers, cancellation, lease, assessment: true, assessmentInputs: plan.Pipeline.SeriesRules.Count > 0 ? inputs.Value with { SourceLease = lease } : null);
            if (snapshot is null || blockers.Count > 0) return ("unavailable", null);
            var issues = snapshot.ScopeIssues?.Values.ToArray() ?? [];
            var reasons = issues.SelectMany(i => i.Distinct()).GroupBy(i => i, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var withheld = issues.Count(i => i.Length > 0);
            var summary = issues.Length == 0 ? null : new ReadinessSeries(issues.Length, issues.Length - withheld,
                0, withheld, reasons, RepeatedDownloadExecution.InHistory(snapshot.State));
            if (!snapshot.SharedComplete) return ("unavailable", summary);
            if (withheld > 0)
                return (issues.All(i => i.Length == 0 || i.All(code => code == "native-history-baseline-not-assessed"))
                    ? "not-assessed" : "partial", summary);
            // Integrity and applicability are checked above. Matching imported seen/retry rows
            // requires real candidate fields; an empty synthetic feed cannot establish that coverage.
            if (plan.StateRules.Seen || plan.StateRules.Movies || plan.StateRules.RetryFailed)
                return ("not-assessed", summary);
            return ("available", summary);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or ArgumentException or Microsoft.Data.Sqlite.SqliteException or SimulationProblem or NativeHistoryOverflowException)
        { return ("unavailable", null); }
    }
}
