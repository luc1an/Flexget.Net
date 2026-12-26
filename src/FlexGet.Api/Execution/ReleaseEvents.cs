using FlexGet.Api.Simulation;
using FlexGet.Api.State;

namespace FlexGet.Api.Execution
{
    /// <summary>The points of a projection a caller can observe.</summary>
    internal enum ProjectionStage { BeforeEvent, BeforeCommit, AfterCommit }

    /// <summary>
    /// Records what an execution discovered and projects the ledger into native release
    /// events. <b>Nothing here may influence an execution</b>: it is called beside the
    /// decisions and submissions, reads them, and swallows its own failures. The ledger stays
    /// the record of every submission; what could not be projected is projected later.
    /// </summary>
    public class ReleaseEvents(NativeStateStore state, IExecutionHistoryStore history, ILogger<ReleaseEvents> logger)
    {
        private const int Batch = 500;

        /// <summary>Lets a test interrupt a projection. Unused by the application.</summary>
        internal Action<ProjectionStage, string>? Observe { get; set; }

        /// <summary>
        /// Records the discoveries of an execution in the ledger, before it submits anything.
        /// The native store is not written here: <see cref="Project"/> runs when the
        /// execution is done, so a busy native store cannot delay a submission.
        /// </summary>
        internal virtual void Discovered(string owner, string executionId, ExecutionCapture capture)
        {
            if (history is not IReleaseLedger ledger) return;
            // Series that cannot even be named: the execution stays without a record.
            if (capture.UnestablishedSeries is { Count: 0 }) return;
            try
            {
                string? baseline;
                try { baseline = state.LatestCompletedImportRun(owner); }
                catch (Exception e) when (e is not OutOfMemoryException) { baseline = null; }
                ledger.RecordDiscoveries(owner, executionId, Observations(capture, baseline));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The execution has no discovery batch, which the unified reader reports.
                logger.LogWarning("Release discoveries could not be recorded: {ErrorType}.", e.GetType().Name);
            }
        }

        /// <summary>In the order of the feed, which is the order pinned FlexGet stores them in.</summary>
        private static ReleaseObservation[] Observations(ExecutionCapture capture, string? baseline) =>
            // A series nothing was matched against gets one record that says so, and no release.
            (capture.UnestablishedSeries ?? []).Select((name, i) => new ReleaseObservation("series:" + (i + 1), new(name),
                "unsupported-discovery-path", baseline))
            .Concat(capture.Discoveries.OrderBy(item => item.Value.SourceIndex).Select(item =>
            {
                var raw = capture.RawEntries.SingleOrDefault(entry => entry.Id == item.Value.SourceIndex);
                var release = (capture.Releases.GetValueOrDefault(item.Key) ?? new()) with
                { TitleDigest = raw is null ? null : ReleaseIdentity.Digest(raw.Title) };
                var complete = release is { Episode: not null, Quality: not null, ProperCount: not null, TitleDigest: not null };
                return new ReleaseObservation(item.Key, release,
                    item.Value.Unverified ?? (complete ? null : "release-identity-incomplete"), baseline);
            })).ToArray();

        /// <summary>Projects whatever of the owner's ledger is not projected yet. Never throws.</summary>
        internal virtual void Project(string owner)
        {
            try { Replay(owner); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Observability.OperationalTelemetry.ProjectionFailures.Add(1);
                Observability.OperationalLog.Write(logger, Observability.OperationalEvents.ProjectionFailed, ("ReasonCode", e.GetType().Name));
            }
        }

        /// <summary>
        /// Projects in ledger order, one transaction per fact, and stops at the first failure,
        /// so a retry continues where it stopped. Repeating it changes nothing.
        /// </summary>
        /// <returns>The number of events written.</returns>
        internal int Replay(string owner, CancellationToken cancellation = default)
        {
            if (history is not IReleaseLedger ledger) return 0;
            var id = ledger.ReleaseLedgerId;
            var written = 0;
            void Apply(NativeReleaseFact fact)
            {
                Observe?.Invoke(ProjectionStage.BeforeEvent, fact.Kind);
                if (state.ProjectRelease(owner, id, fact, () => Observe?.Invoke(ProjectionStage.BeforeCommit, fact.Kind), cancellation))
                    written++;
                Observe?.Invoke(ProjectionStage.AfterCommit, fact.Kind);
            }

            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var observations = ledger.Observations(owner, state.ObservationCheckpoint(owner, id, cancellation), Batch);
                foreach (var item in observations)
                    Apply(new("observed", item.ExecutionId, item.EntryId, item.Sequence, item.Release.ConfiguredSeries,
                        item.Release.CanonicalSeries, item.Release.Episode, item.Release.Quality, item.Release.ProperCount,
                        item.Release.TitleDigest, BaselineRun: item.BaselineRun, Refusal: item.Unverified));
                if (observations.Count < Batch) break;
            }

            var stored = state.ReleaseEventIds(owner, id);
            foreach (var intent in ledger.SubmissionIntents(owner))
            {
                cancellation.ThrowIfCancellationRequested();
                if (Outcome(intent) is { } fact && !stored.Contains(NativeStateStore.ReleaseEventId(id, fact))) Apply(fact);
            }
            return written;
        }

        /// <summary>
        /// The event of an intent as it is now, or null. An open intent has no outcome. A task
        /// intent without any series name is not a series release.
        /// </summary>
        internal static NativeReleaseFact? Outcome(StoredSubmissionIntent intent)
        {
            var kind = intent.State switch
            {
                IntentOutcome.HandedOffState => intent.Provenance == "reconciled" ? "reconciled" : "handed-off",
                IntentOutcome.NotSubmittedState => "not-submitted",
                IntentOutcome.UncertainState => "uncertain",
                _ => null
            };
            var manual = intent.Kind == "manual";
            if (kind is null || !manual && intent.ConfiguredSeries is null && intent.CanonicalSeries is null) return null;
            var refusal = manual ? "manual-submission-unattributed"
                : intent is { Episode: not null, Quality: not null, ProperCount: not null, TitleDigest: not null } ? null
                : "release-identity-incomplete";
            return new(kind, intent.ExecutionId, intent.EntryId, intent.Sequence, intent.ConfiguredSeries, intent.CanonicalSeries,
                intent.Episode, intent.Quality, intent.ProperCount, intent.TitleDigest, intent.Provenance, Refusal: refusal);
        }
    }
}
