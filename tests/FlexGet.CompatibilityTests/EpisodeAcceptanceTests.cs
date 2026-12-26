using System.Text.Json;
using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EpisodeAcceptanceTests
    {
        private static readonly DateTimeOffset Clock = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        private static EpisodeDecisionCandidate Candidate(string id = "E1", string title = "Show S01E01 720p") =>
            new(id, StatefulProbe.Parse(title, "Show")!, StatefulProbe.Quality("720p"), 0);
        private static EpisodeAcceptanceSnapshot History(bool complete = true, EpisodeHistoryRecord[]? rows = null) => new("Show", complete, true, true, rows ?? []);
        public static IEnumerable<object[]> Cases()
        {
            foreach (var name in new[] { "episode-acceptance-cases.json", "episode-tracking-cases.json", "episode-history-cases.json" })
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));
                foreach (var c in document.RootElement.EnumerateArray()) yield return [c.GetProperty("id").GetString()!, c.Clone()];
            }
        }
        [Theory, MemberData(nameof(Cases))]
        public void PinnedAcceptanceAndOfflineComposition(string id, JsonElement fixture)
        {
            Assert.True(JsonElement.DeepEquals(fixture.GetProperty("expected"), JsonSerializer.SerializeToElement(StatefulProbe.EpisodeAcceptance(fixture))), id);
            var snapshot = fixture.GetProperty("snapshot");
            var releases = snapshot.GetProperty("releases").EnumerateArray().Select(r => new
            {
                id = r.GetProperty("id").GetString(),
                identifier = r.GetProperty("identifier").GetString(),
                quality = r.GetProperty("quality").GetString(),
                properCount = r.GetProperty("proper").GetInt32(),
                downloaded = r.GetProperty("downloaded").GetBoolean()
            }).ToArray();
            var stateJson = JsonSerializer.Serialize(new
            {
                profile = "synthetic-preview-state-v1",
                complete = true,
                episodeAcceptance = new { profile = "complete-single-series-episodes-v1", seriesName = "Show", complete = true, beginAbsent = true, seasonPacksAbsent = true, releases }
            });
            var state = PreviewInputJson.ReadState(stateJson);
            var before = JsonSerializer.Serialize(state);
            var config = "tasks: {fixture: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep, upgrade: " +
                fixture.GetProperty("upgrade").GetBoolean().ToString().ToLowerInvariant() + ", propers: " + fixture.GetProperty("propers").GetBoolean().ToString().ToLowerInvariant() + "}}]}}";
            var entries = fixture.GetProperty("entries").EnumerateArray().Select(e => new CapturedEntry(e.GetProperty("title").GetString(), "https://fixture.invalid/" + e.GetProperty("id").GetString())).ToArray();
            var request = new DecisionPreviewRequest("T1", new(entries), state, Clock);
            var first = DecisionPreviewEngine.Preview(config, request);
            Assert.Equal(PreviewStatus.Completed, first.Status);
            Assert.Equal(fixture.GetProperty("expected").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("decision").GetString()), first.Entries.Select(e => e.Decision.ToString()));
            Assert.All(first.Entries, e => Assert.Contains(e.Provenance, p => p.Plugin == "series" && p.Phase == "Filter" && p.Priority == 128 && p.Evaluated));
            foreach (var (expected, actual) in fixture.GetProperty("expected").GetProperty("items").EnumerateArray().Zip(first.Entries))
            {
                var reason = expected.GetProperty("reason").GetString();
                Assert.Contains(actual.Provenance, p => p.Plugin == "series" && p.Phase == "Filter" &&
                    p.Code == (reason == "None" ? "single-episode-acceptance-evaluated" : "Episode" + reason));
            }
            Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(DecisionPreviewEngine.Preview(config, request)));
            Assert.False(first.FullRuntimeSupported); Assert.False(first.SideEffectsEnabled);
            Assert.Equal(before, JsonSerializer.Serialize(state));
            Assert.Equal(releases.Length, state.EpisodeAcceptance!.Releases.Count);
        }

        [Fact]
        public void MissingAmbiguousAndUnsupportedHistoryNeverAccept()
        {
            var row = new EpisodeHistoryRecord("R1", "S01E01", StatefulProbe.Quality("720p"), 0, true);
            foreach (var (history, status) in new[] {
                (History(false), StateStatus.MissingState),
                (History(rows: [row with { Identifier = "S001E01" }]), StateStatus.Unsupported),
                (History(rows: [row, row with { Downloaded = false }]), StateStatus.AmbiguousState),
                (new EpisodeAcceptanceSnapshot("Show", true, false, true, []), StateStatus.Unsupported),
                (new EpisodeAcceptanceSnapshot("Show", true, true, false, []), StateStatus.Unsupported),
                (new EpisodeAcceptanceSnapshot("Other", true, true, true, []), StateStatus.Unsupported) })
            {
                var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate()], history, new());
                Assert.Equal(status, result.Status); Assert.Empty(result.Items);
            }
        }

        [Theory]
        [InlineData("S01E01", "S01E09", EntryState.Accepted)]
        [InlineData("S01E09", "S01E01", EntryState.Accepted)]
        [InlineData("S02E00", "S01E99", EntryState.Accepted)]
        [InlineData("S01E99", "S02E01", EntryState.Accepted)]
        [InlineData("S00E01", "S01E01", EntryState.Rejected)]
        [InlineData("S01E00", "S00E01", EntryState.Rejected)]
        public void TrackingIsNotAnAdjacentOrForwardOnlyPolicy(string identifier, string prior, EntryState expected)
        {
            var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate(title: "Show " + identifier + " 720p")],
                History(rows: [new("R1", prior, StatefulProbe.Quality("720p"), 0, true)]), new());
            Assert.Equal(StateStatus.Completed, result.Status);
            Assert.Equal(expected, Assert.Single(result.Items).Decision);
        }

        [Theory]
        [InlineData("S1E01")]
        [InlineData("S001E01")]
        [InlineData("S01E1")]
        [InlineData("S9999999999999999999999999E01")]
        [InlineData("S2147483648E01")]
        public void TrackingCannotInferUnboundedOrAliasedHistoryIdentity(string identifier)
        {
            var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate()],
                History(rows: [new("R1", identifier, StatefulProbe.Quality("720p"), 0, true)]), new());
            Assert.NotEqual(StateStatus.Completed, result.Status); Assert.Empty(result.Items);
        }

        [Fact]
        public void ContradictoryOtherEpisodeHistoryAndIncompleteSnapshotsRemainUnevaluable()
        {
            var row = new EpisodeHistoryRecord("R1", "S02E01", StatefulProbe.Quality("720p"), 0, true);
            // One record identity naming two releases is a contradiction, wherever it is.
            var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate()], History(rows: [row, row with { Downloaded = false }]), new());
            Assert.Equal(StateStatus.AmbiguousState, result.Status); Assert.Empty(result.Items);
            Assert.Equal(StateStatus.MissingState, EpisodeAcceptanceEvaluator.Evaluate([Candidate()], History(false, [row]), new()).Status);
        }

        [Fact]
        public void ParserOnlyProfileDoesNotEvaluateTrackingOrAcceptEpisodes()
        {
            var report = Preview(", parse_only: true", new("s", true));
            Assert.Equal(PreviewDecision.Undecided, Assert.Single(report.Entries).Decision);
            Assert.DoesNotContain(report.Entries.SelectMany(e => e.Provenance), p => p.Plugin == "series" && p.Phase == "Filter" && p.Evaluated);
        }
        [Theory]
        [InlineData("Show S01")]
        [InlineData("Show S01E01E02")]
        [InlineData("Show 2026.10.20")]
        [InlineData("Show Special")]
        public void UnsupportedIdentitiesNeverAccept(string title)
        {
            var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate(title: title)], History(), new());
            Assert.Contains(result.Status, new[] { StateStatus.Unsupported, StateStatus.InvalidInput }); Assert.Empty(result.Items);
        }
        [Fact]
        public void BoundsCancellationAndMixedEpisodesReturnNoPartialDecisions()
        {
            Assert.Empty(EpisodeAcceptanceEvaluator.Evaluate([Candidate()], History(), new(), cancellation: new(true)).Items);
            Assert.Equal(StateStatus.LimitExceeded, EpisodeAcceptanceEvaluator.Evaluate([Candidate()], History(rows:
                [new("R1", "S01E01", StatefulProbe.Quality("720p"), 0, false)]), new(), maxRecords: 0).Status);
            Assert.Equal(StateStatus.Unsupported, EpisodeAcceptanceEvaluator.Evaluate([Candidate(), Candidate("E2", "Show S01E02 720p")], History(), new()).Status);
            Assert.Equal(StateStatus.InvalidInput, EpisodeAcceptanceEvaluator.Evaluate([Candidate(), Candidate()], History(), new()).Status);
        }

        private static DecisionPreviewReport Preview(string settings, SyntheticState? state, CapturedEntry[]? entries = null) => DecisionPreviewEngine.Preview(
            "tasks: {fixture: {seen: false, retry_failed: false, series: [{Show: {identified_by: ep" + settings + "}}]}}",
            new("T1", new(entries ?? [new("Show S01E01 720p", "https://fixture.invalid/E1")]), state, Clock));
        [Theory]
        [InlineData(", season_packs: true")]
        [InlineData(", begin: S01E01")]
        [InlineData(", timeframe: 1 day")]
        [InlineData(", target: 1080p")]
        [InlineData(", qualities: [720p]")]
        [InlineData(", propers: 2 days")]
        [InlineData(", tracking: true")]
        [InlineData(", tracking: false")]
        [InlineData(", latest: S01E01")]
        [InlineData(", quality: 720p")]
        public void UnverifiedSeriesOptionsRemainUnsupported(string settings)
        {
            var report = Preview(settings, new("snapshot", true));
            Assert.Equal(PreviewStatus.Partial, report.Status);
            Assert.DoesNotContain(report.Entries, e => e.Decision == PreviewDecision.Accepted);
            Assert.Contains(report.Issues, i => i.Plugin == "series" && i.Code == "unsupported-plugin-configuration");
        }
        [Fact]
        public void MissingSnapshotAndDuplicateReleaseIdentitiesAreBlocked()
        {
            foreach (var state in new SyntheticState?[] { null, new("s", true), new("s", false, episodeAcceptance: History()) })
                Assert.DoesNotContain(Preview("", state).Entries, e => e.Decision == PreviewDecision.Accepted);
            var entry = new CapturedEntry("Show S01E01 720p", "https://fixture.invalid/E1");
            var report = Preview("", new("s", true, episodeAcceptance: History()), [entry, entry]);
            Assert.Equal(PreviewStatus.Partial, report.Status); Assert.DoesNotContain(report.Entries, e => e.Decision == PreviewDecision.Accepted);
        }
        [Fact]
        public void ExistsSeriesAndPriorRejectionRemainIndependentGates()
        {
            const string yaml = "tasks: {fixture: {seen: false, retry_failed: false, exists_series: /synthetic, series: [{Show: {identified_by: ep}}]}}";
            var report = DecisionPreviewEngine.Preview(yaml, new("T1", new([new("Show S01E01 720p", "https://fixture.invalid/E1")]), new("s", true, episodeAcceptance: History()), Clock));
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Accepted, entry.ObservedDecision); Assert.Equal(PreviewDecision.Blocked, entry.Decision);
            Assert.Contains(entry.Blockers, b => b.Plugin == "exists_series");
            var rejected = Preview("", new("s", true, episodeAcceptance: History()), [new("Show S01E01 720p", "https://fixture.invalid/E1", initialDecision: EntryState.Rejected)]);
            Assert.Equal(PreviewDecision.Rejected, Assert.Single(rejected.Entries).Decision);
        }

        [Fact]
        public void ContentFilteringRunsAfterAcceptanceAndPriorRejectionsDoNotCompete()
        {
            const string yaml = "tasks: {fixture: {seen: false, retry_failed: false, content_filter: {reject: '*.exe'}, series: [{Show: {identified_by: ep}}]}}";
            var report = DecisionPreviewEngine.Preview(yaml, new("T1", new([
                new("Show S01E01 1080p", "https://fixture.invalid/E1", initialDecision: EntryState.Rejected),
                new("Show S01E01 720p", "https://fixture.invalid/E2", files: ["fixture.exe"])]), new("s", true, episodeAcceptance: History()), Clock));
            Assert.Equal(PreviewStatus.Completed, report.Status);
            Assert.All(report.Entries, e => Assert.Equal(PreviewDecision.Rejected, e.Decision));
            var second = report.Entries[1];
            Assert.Contains(second.Provenance, p => p.Plugin == "series" && p.Phase == "Filter" && p.After == PreviewDecision.Accepted);
            Assert.Contains(second.Provenance, p => p.Plugin == "content_filter" && p.Before == PreviewDecision.Accepted && p.After == PreviewDecision.Rejected);
        }

        [Fact]
        public void MalformedPrivateSnapshotFailsWithoutEchoingValues()
        {
            const string secret = "PRIVATE_MARKER";
            foreach (var json in new[] {
                "{\"profile\":\"synthetic-preview-state-v1\",\"complete\":true,\"episodeAcceptance\":{\"profile\":\"" + secret + "\"}}",
                "{\"profile\":\"synthetic-preview-state-v1\",\"complete\":true,\"episodeAcceptance\":{\"profile\":\"complete-single-series-episodes-v1\",\"seriesName\":\"" + secret + "\",\"complete\":true,\"beginAbsent\":true,\"seasonPacksAbsent\":true,\"releases\":[],\"database\":\"" + secret + "\"}}" })
            {
                var error = Assert.Throws<InvalidDataException>(() => PreviewInputJson.ReadState(json));
                Assert.DoesNotContain(secret, error.ToString());
            }
            var report = Preview("", new("s", true, episodeAcceptance: new(secret, true, true, true, [])));
            Assert.DoesNotContain(secret, JsonSerializer.Serialize(report));
            Assert.DoesNotContain(report.Entries, e => e.Decision == PreviewDecision.Accepted);
        }
    }
}
