using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.ConfigurationPreview;
using FlexGet.Core.Execution;
using FlexGet.DecisionPreview;
using FlexGet.DecisionPreview.Cli;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class DecisionPreviewTests
    {
        private static readonly DateTimeOffset Clock = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        private static SyntheticState Empty => new("snapshot", true);
        private static CapturedEntry Entry(string title = "Fixture.720p", EntryState decision = EntryState.Undecided,
            string[]? files = null, IReadOnlyDictionary<string, StateAtom>? metadata = null) =>
            new(title, "https://fixture.invalid/private?key=URL_SECRET", files: files, metadata: metadata, initialDecision: decision);
        private static DecisionPreviewReport Run(string config, CapturedEntry[]? entries = null, SyntheticState? state = null, string? order = "seen-first",
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? movieIds = null) =>
            DecisionPreviewEngine.Preview("tasks: {private_task: " + config + "}", new("T1", new(entries ?? [Entry()]), state, Clock, order) { MovieIds = movieIds });

        public static IEnumerable<object[]> ReferenceCases() => JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures/decision-preview-cases.json"))).RootElement.EnumerateArray()
            .Select(item => new object[] { item.GetProperty("id").GetString()!, item.GetRawText() });

        [Theory, MemberData(nameof(ReferenceCases))]
        public void RealConfigurationCompositionMatchesUpstreamGolden(string id, string json)
        {
            _ = id;
            using var document = JsonDocument.Parse(json);
            var fixture = document.RootElement;
            var input = fixture.TryGetProperty("feedBase64", out var bytes) ? new CapturedInput(feed: Convert.FromBase64String(bytes.GetString()!)) :
                PreviewInputJson.ReadInput(fixture.GetProperty("input").GetRawText());
            var request = new DecisionPreviewRequest("T1", input, PreviewInputJson.ReadState(fixture.GetProperty("state").GetRawText()),
                PreviewInputJson.Clock(fixture.GetProperty("clock").GetString()!), fixture.GetProperty("order").GetString());
            var report = DecisionPreviewEngine.Preview(fixture.GetProperty("yaml").GetString()!, request);
            var expected = fixture.GetProperty("expected");
            Assert.Equal(PreviewStatus.Completed, report.Status);
            Assert.Equal(expected.GetProperty("decisions").EnumerateArray().Select(value => value.GetString()), report.Entries.Select(value => value.Decision.ToString()));
            Assert.Equal(expected.GetProperty("provisional").EnumerateArray().Select(value => value.GetBoolean()), report.Entries.Select(value => value.Provisional));
            Assert.Equal(expected.GetProperty("series").EnumerateArray().Select(value => value.ValueKind == JsonValueKind.Null ? (bool?)null : value.GetBoolean()), report.Entries.Select(value => value.SeriesIdentified));
            for (int i = 0; i < report.Entries.Count; i++)
            {
                var stages = report.Entries[i].Provenance.Where(evidence => evidence.Evaluated && evidence.Plugin is not ("template" or "captured-input"))
                    .Select(evidence => new[] { evidence.Plugin, evidence.Before!.Value.ToString(), evidence.After!.Value.ToString() }).ToArray();
                Assert.Equal(expected.GetProperty("stages")[i].EnumerateArray().Select(stage => stage.EnumerateArray().Select(value => value.GetString()!).ToArray()).ToArray(), stages);
                Assert.Equal(expected.GetProperty("qualityRules")[i].EnumerateArray().Select(value => value.GetString()),
                    report.Entries[i].Provenance.FirstOrDefault(evidence => evidence.Plugin == "quality")?.RuleIds ?? []);
                Assert.Equal(expected.GetProperty("deferred")[i].EnumerateArray().Select(value => value.GetString()), report.Entries[i].PotentialActions.Where(a => a.Condition == "ObservedDeferredRequest").Select(a => a.Category));
            }
            var normalization = JsonSerializer.SerializeToElement(DecisionPreviewEngine.Normalization(fixture.GetProperty("yaml").GetString()!, request));
            Assert.True(JsonElement.DeepEquals(expected.GetProperty("normalization"), normalization));
        }

        [Theory]
        [InlineData("720p", PreviewDecision.Undecided)]
        [InlineData("1080p", PreviewDecision.Rejected)]
        public void QualityNeverInventsAcceptance(string requirements, PreviewDecision expected)
        {
            var report = Run("{seen: false, retry_failed: false, quality: " + requirements + "}");
            var entry = Assert.Single(report.Entries);
            Assert.Equal(expected, entry.Decision);
            Assert.Equal(expected, entry.ObservedDecision);
            Assert.False(entry.Provisional);
            Assert.Contains(entry.Provenance, evidence => evidence.Plugin == "quality" && evidence.Evaluated && evidence.Priority == 175);
            Assert.False(report.FullRuntimeSupported); Assert.False(report.SideEffectsEnabled);
        }

        [Fact]
        public void DefaultBuiltinsRequireExplicitStateAndTieOrder()
        {
            var missing = Run("{quality: 1080p}");
            Assert.Equal(PreviewDecision.Blocked, Assert.Single(missing.Entries).Decision);
            Assert.Equal(PreviewDecision.Rejected, missing.Entries[0].ObservedDecision);
            Assert.Contains(missing.Issues, i => i.Code == "complete-synthetic-state-required");
            var order = Run("{}", state: Empty, order: null);
            Assert.Equal(PreviewDecision.Blocked, Assert.Single(order.Entries).Decision);
            Assert.Contains(order.Issues, i => i.Code == "equal-priority-order-required");
            Assert.Equal(PreviewDecision.Undecided, Assert.Single(Run("{}", state: Empty).Entries).Decision);
        }

        [Fact]
        public void SeenUsesCrossFieldValuesAndOpaqueTaskScope()
        {
            var snapshot = new SyntheticState("snapshot", true, [new("s1", "owner1", "T2", false, "unrelated_field", "Fixture.720p", Clock)]);
            var global = Run("{retry_failed: false, seen: global}", state: snapshot);
            Assert.Equal(PreviewDecision.Rejected, Assert.Single(global.Entries).Decision);
            Assert.Contains(global.Entries[0].Provenance, p => p.Plugin == "seen" && p.Code == "state-PreviouslySeen");
            Assert.Equal(PreviewDecision.Undecided, Assert.Single(Run("{retry_failed: false, seen: local}", state: snapshot).Entries).Decision);
        }

        [Theory]
        [InlineData(3, -1, PreviewDecision.Undecided)]
        [InlineData(3, 0, PreviewDecision.Undecided)]
        [InlineData(3, 1, PreviewDecision.Rejected)]
        [InlineData(4, -1, PreviewDecision.Rejected)]
        public void RetryUsesExplicitClockAndStrictCountBoundary(int count, int delta, PreviewDecision expected)
        {
            var snapshot = new SyntheticState("snapshot", true, failures: [new("f1", "Fixture.720p", Entry().Url!, count, Clock.AddSeconds(delta))]);
            Assert.Equal(expected, Assert.Single(Run("{seen: false, retry_failed: true}", state: snapshot).Entries).Decision);
        }

        [Fact]
        public void MovieIdsAreTypedAndDuplicatesAreSuppressedOnlyAmongAcceptedEntries()
        {
            CapturedEntry Movie(StateAtom id, EntryState decision) => Entry(decision: decision, metadata: new Dictionary<string, StateAtom> { ["tmdb_id"] = id });
            var different = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Movie(StateAtom.From(1L), EntryState.Accepted), Movie(StateAtom.From("1"), EntryState.Accepted)], Empty);
            Assert.All(different.Entries, e => Assert.Equal(PreviewDecision.Accepted, e.Decision));
            var same = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Movie(StateAtom.From(1L), EntryState.Accepted), Movie(StateAtom.From(1L), EntryState.Accepted)], Empty);
            Assert.Equal(PreviewDecision.Rejected, same.Entries[1].Decision);
            var undecided = Run("{seen: false, retry_failed: false, seen_movies: loose}", [Movie(StateAtom.From(1L), EntryState.Undecided), Movie(StateAtom.From(1L), EntryState.Undecided)], Empty);
            Assert.All(undecided.Entries, e => Assert.Equal(PreviewDecision.Undecided, e.Decision));
        }

        private static CapturedEntry Movie(string field, string value, EntryState decision = EntryState.Undecided) =>
            Entry(decision: decision, metadata: new Dictionary<string, StateAtom> { [field] = StateAtom.From(value) });
        private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Ids(params (string Entry, string Field, string Value)[] values) =>
            values.GroupBy(value => value.Entry, StringComparer.Ordinal).ToDictionary(group => group.Key,
                group => (IReadOnlyDictionary<string, string>)group.ToDictionary(value => value.Field, value => value.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        private static DecisionPreviewReport Feed(string config, string extra, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? movieIds = null) =>
            DecisionPreviewEngine.Preview("tasks: {private_task: " + config + "}",
                new("T1", new(feed: Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/1</link>" + extra + "</item></channel></rss>")), Empty, Clock, "seen-first") { MovieIds = movieIds });

        [Fact]
        public void ImdbLookupWithoutAdapterEvidenceIsReportedAsUnsupported()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: true}", state: Empty);
            var issue = Assert.Single(report.Issues, i => i.Plugin == "imdb_lookup");
            Assert.Equal("unsupported-plugin-configuration", issue.Code);
            Assert.True(issue.BlocksDecision);
            Assert.False(Assert.Single(report.Plugins, p => p.Plugin == "imdb_lookup").OfflineDecisionSupported);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Unsupported, entry.Decision);
            // The candidate level decision is preserved: without a verified identity the entry is rejected.
            Assert.Equal(PreviewDecision.Rejected, entry.ObservedDecision);
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
            Assert.Equal(PreviewStatus.Partial, report.Status);
        }

        [Fact]
        public void AnEmptyEnrichmentResultIsNotProofOfAVerifiedIdentity()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: true}", state: Empty,
                movieIds: new Dictionary<string, IReadOnlyDictionary<string, string>>());
            Assert.Contains(report.Issues, i => i.Plugin == "imdb_lookup" && i.Code == "unsupported-plugin-configuration" && i.BlocksDecision);
            Assert.False(Assert.Single(report.Plugins, p => p.Plugin == "imdb_lookup").OfflineDecisionSupported);
        }

        [Fact]
        public void AdapterEvidenceMakesImdbLookupSupported()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: true}", state: Empty,
                movieIds: Ids(("E1", "imdb_id", "tt1234567")));
            Assert.DoesNotContain(report.Issues, i => i.Plugin == "imdb_lookup");
            Assert.True(Assert.Single(report.Plugins, p => p.Plugin == "imdb_lookup").OfflineDecisionSupported);
            Assert.DoesNotContain(Assert.Single(report.Entries).Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void ADisabledLookupIsNeverBlocked()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: false}", state: Empty);
            Assert.DoesNotContain(report.Issues, i => i.Plugin == "imdb_lookup");
            Assert.True(Assert.Single(report.Plugins, p => p.Plugin == "imdb_lookup").OfflineDecisionSupported);
        }

        [Theory]
        [InlineData("imdb_id", "not-an-id")]
        [InlineData("imdb_id", "tt123")]
        [InlineData("tmdb_id", "0")]
        [InlineData("trakt_movie_id", "-1")]
        public void MalformedIdentifiersNeverSatisfyStrictMatching(string field, string value)
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Movie(field, value)], Empty);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void MalformedFeedIdentifiersNeverSatisfyStrictMatching()
        {
            var entry = Assert.Single(Feed("{seen: false, retry_failed: false, seen_movies: strict}", "<imdb_id>not-an-id</imdb_id>").Entries);
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void ConflictingIdentifiersNeverSatisfyStrictMatching()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Movie("imdb_id", "tt1111111")], Empty,
                movieIds: Ids(("E1", "imdb_id", "tt2222222")));
            var entry = Assert.Single(report.Entries);
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void EachEntryKeepsItsOwnMovieIdentity()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Entry(), Entry()], Empty,
                movieIds: Ids(("E1", "imdb_id", "tt1234567")));
            Assert.DoesNotContain(report.Entries[0].Provenance, p => p.Code == "state-MovieIdMissing");
            Assert.Contains(report.Entries[1].Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void DifferentMovieIdentitiesAreNotDuplicates()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}",
                [Movie("imdb_id", "tt1111111", EntryState.Accepted), Movie("imdb_id", "tt2222222", EntryState.Accepted)], Empty);
            Assert.All(report.Entries, entry => Assert.DoesNotContain(entry.Provenance, p => p.Code is "state-DuplicateMovie" or "state-MovieIdMissing"));
        }

        [Fact]
        public void StrictMatchingUsesTheVerifiedIdentifier()
        {
            var snapshot = new SyntheticState("snapshot", true, [new("s1", "owner1", null, false, "imdb_id", "tt1234567", Clock)]);
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Entry()], snapshot,
                movieIds: Ids(("E1", "imdb_id", "tt1234567")));
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Plugin == "seen_movies" && p.Code == "state-PreviouslySeen");
        }

        [Fact]
        public void InvalidAdapterIdentifiersAreRejected()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Entry()], Empty,
                movieIds: Ids(("E1", "imdb_id", "not-an-id")));
            Assert.Equal(PreviewStatus.InvalidInput, report.Status);
            Assert.Contains(report.Issues, i => i.Code == "invalid-movie-metadata");
        }

        [Fact]
        public void TheAdapterPlanIsRebuiltWithTheAcquiredEvidence()
        {
            const string yaml = "tasks: {private_task: {seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: true}}";
            var expanded = TaskPreviewReader.Select(yaml, "T1", default).Expansion.Configuration!;
            var before = ConfigurationAdapter.Build(expanded, new("T1", new([Entry()]), Empty, Clock, "seen-first"), default);
            var after = ConfigurationAdapter.Build(expanded, new("T1", new([Entry()]), Empty, Clock, "seen-first")
            { MovieIds = Ids(("E1", "imdb_id", "tt1234567")) }, default);
            var report = DecisionPreviewEngine.Preview(yaml, new("T1", new([Entry()]), Empty, Clock, "seen-first")
            { MovieIds = Ids(("E1", "imdb_id", "tt1234567")) });
            // Without the acquired evidence the plugin cannot be evaluated; with it the adapter and
            // the engine report the same capability and the same issues.
            Assert.Contains(before.Issues, issue => issue.Plugin == "imdb_lookup");
            Assert.DoesNotContain(after.Issues, issue => issue.Plugin == "imdb_lookup");
            Assert.Equal(report.Issues.Where(issue => issue.Plugin == "imdb_lookup"), after.Issues.Where(issue => issue.Plugin == "imdb_lookup"));
            Assert.Equal(report.Plugins.Where(capability => capability.Plugin == "imdb_lookup"), after.Capabilities.Where(capability => capability.Plugin == "imdb_lookup"));
        }

        private static DecisionPreviewReport IdentityPreview(bool feed, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> evidence,
            SyntheticState? state = null, bool conflict = false, bool lookup = false)
        {
            const string yaml = "tasks: {private_task: {seen: false, retry_failed: false, seen_movies: strict";
            var input = feed
                ? new CapturedInput(feed: Encoding.UTF8.GetBytes("<rss version='2.0'><channel><item><title>Movie</title><link>https://fixture.invalid/1</link><tmdb_id>42</tmdb_id></item></channel></rss>"))
                : new CapturedInput([Movie("tmdb_id", "42", EntryState.Accepted)]);
            return DecisionPreviewEngine.Preview(yaml + (lookup ? ", imdb_lookup: true}}" : "}}"),
                new("T1", input, state ?? Empty, Clock, "seen-first") { MovieIds = evidence,
                    MovieIdentityConflicts = conflict ? new HashSet<string> { "E1" } : null });
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public void EmptyAndPartialEvidencePreserveEntryHistory(bool feed, bool partial)
        {
            var evidence = partial ? Ids(("E1", "imdb_id", "tt1234567"))
                : new Dictionary<string, IReadOnlyDictionary<string, string>> { ["E1"] = new Dictionary<string, string>() };
            var state = new SyntheticState("snapshot", true, [new("s1", "owner1", null, false, "tmdb_id", "42", Clock)]);
            var entry = Assert.Single(IdentityPreview(feed, evidence, state).Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Code == "state-PreviouslySeen");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PartialEvidenceAlsoAddsNewHistoryAssertions(bool feed)
        {
            var state = new SyntheticState("snapshot", true, [new("s1", "owner1", null, false, "imdb_id", "tt1234567", Clock)]);
            var entry = Assert.Single(IdentityPreview(feed, Ids(("E1", "imdb_id", "tt1234567")), state).Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Code == "state-PreviouslySeen");
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public void IdentityConflictsAreExplicitAndBlockTheCandidate(bool feed, bool adapterConflict)
        {
            var entry = Assert.Single(IdentityPreview(feed, adapterConflict
                ? new Dictionary<string, IReadOnlyDictionary<string, string>>() : Ids(("E1", "tmdb_id", "43")), conflict: adapterConflict).Entries);
            Assert.Equal(PreviewDecision.Blocked, entry.Decision);
            Assert.Equal(PreviewDecision.Rejected, entry.ObservedDecision);
            Assert.Contains(entry.Blockers, p => p.Code == "conflicting-movie-identifiers");
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Theory]
        [InlineData("E1", "")]
        [InlineData("E1", "bad")]
        [InlineData("E1", "tt1234567\n")]
        [InlineData("E99", "tt1234567")]
        public void CapabilityRequiresUsableEvidenceForAnActualCandidate(string id, string value)
        {
            const string yaml = "tasks: {private_task: {seen: false, retry_failed: false, imdb_lookup: true}}";
            var evidence = value == "" ? new Dictionary<string, IReadOnlyDictionary<string, string>> { [id] = new Dictionary<string, string>() }
                : Ids((id, "imdb_id", value));
            var expanded = TaskPreviewReader.Select(yaml, "T1", default).Expansion.Configuration!;
            var plan = ConfigurationAdapter.Build(expanded, new("T1", new([Entry()]), Empty, Clock, "seen-first") { MovieIds = evidence }, default);
            Assert.Contains(plan.Issues, p => p.Plugin == "imdb_lookup" && p.BlocksDecision);
            Assert.False(Assert.Single(plan.Capabilities, p => p.Plugin == "imdb_lookup").OfflineDecisionSupported);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void MixedCandidateEvidenceUsesTheCorrectOrdinals(bool feed)
        {
            const string yaml = "tasks: {private_task: {seen: false, retry_failed: false, seen_movies: strict, imdb_lookup: true}}";
            var input = feed ? new CapturedInput(feed: Encoding.UTF8.GetBytes("<rss version='2.0'><channel>" + string.Concat(Enumerable.Range(1, 3)
                .Select(i => $"<item><title>Movie {i}</title><link>https://fixture.invalid/{i}</link></item>")) + "</channel></rss>"))
                : new CapturedInput([Entry(decision: EntryState.Accepted), Entry(decision: EntryState.Accepted), Entry(decision: EntryState.Accepted)]);
            var evidence = new Dictionary<string, IReadOnlyDictionary<string, string>>(Ids(("E1", "imdb_id", "tt1234567"), ("E3", "tmdb_id", "43")))
                { ["E2"] = new Dictionary<string, string>() };
            var report = DecisionPreviewEngine.Preview(yaml, new("T1", input, Empty, Clock, "seen-first") { MovieIds = evidence });
            Assert.DoesNotContain(report.Issues, p => p.Plugin == "imdb_lookup");
            Assert.Equal(new[] { "E1", "E2", "E3" }, report.Entries.Select(e => e.EntryId));
            Assert.Equal(feed ? PreviewDecision.Undecided : PreviewDecision.Accepted, report.Entries[0].Decision);
            Assert.Equal(PreviewDecision.Rejected, report.Entries[1].Decision);
            Assert.Equal(feed ? PreviewDecision.Undecided : PreviewDecision.Accepted, report.Entries[2].Decision);
            Assert.Contains(report.Entries[1].Provenance, p => p.Code == "state-MovieIdMissing");
        }

        public static IEnumerable<object[]> MovieIdentifierCases()
        {
            foreach (var field in new[] { "imdb_id", "tmdb_id", "trakt_movie_id" })
            {
                var valid = field == "imdb_id" ? "tt1234567" : "42";
                foreach (var value in new[] { "", valid + "\n", " " + valid, valid + " ", valid.Insert(3 > valid.Length ? 1 : 3, " ") })
                    yield return [field, value, false];
                foreach (var length in field == "imdb_id" ? new[] { 6, 7, 10, 11 } : new[] { 1, 18, 19 })
                    yield return [field, (field == "imdb_id" ? "tt" : "") + new string('1', length), field == "imdb_id" ? length is 7 or 10 : length <= 18];
            }
        }

        [Fact]
        public void InvalidCapturedEntriesDoNotShiftAdapterAssociations()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}",
                [new CapturedEntry(null, "https://fixture.invalid/invalid"), Entry(decision: EntryState.Accepted), Entry(decision: EntryState.Accepted)], Empty,
                movieIds: Ids(("E2", "imdb_id", "tt1234567")));
            Assert.Equal(new[] { "E1", "E2", "E3" }, report.Entries.Select(e => e.EntryId));
            Assert.Equal(PreviewDecision.Unsupported, report.Entries[0].Decision);
            Assert.Equal(PreviewDecision.Accepted, report.Entries[1].Decision);
            Assert.Equal(PreviewDecision.Rejected, report.Entries[2].Decision);
        }

        [Fact]
        public void MergedIdentifiersStillProtectAgainstDuplicatesInTheAcceptedBatch()
        {
            var report = Run("{seen: false, retry_failed: false, seen_movies: strict}",
                [Movie("tmdb_id", "42", EntryState.Accepted), Movie("tmdb_id", "42", EntryState.Accepted)], Empty,
                movieIds: Ids(("E1", "imdb_id", "tt1234567"), ("E2", "imdb_id", "tt7654321")));
            Assert.Equal(PreviewDecision.Accepted, report.Entries[0].Decision);
            Assert.Equal(PreviewDecision.Rejected, report.Entries[1].Decision);
            Assert.Contains(report.Entries[1].Provenance, p => p.Code == "state-DuplicateMovie");
        }

        [Theory]
        [MemberData(nameof(MovieIdentifierCases))]
        public void MovieIdentifierSyntaxIsStrictAtThePreviewBoundary(string field, string value, bool valid)
        {
            Assert.Equal(valid, MovieIdentifiers.IsValid(field, value));
            var entry = Assert.Single(Run("{seen: false, retry_failed: false, seen_movies: strict}", [Movie(field, value, EntryState.Accepted)], Empty).Entries);
            Assert.Equal(valid ? PreviewDecision.Accepted : PreviewDecision.Rejected, entry.Decision);
            var adapter = Run("{seen: false, retry_failed: false, seen_movies: strict}", [Entry(decision: EntryState.Accepted)], Empty,
                movieIds: Ids(("E1", field, value)));
            Assert.Equal(valid ? PreviewStatus.Completed : PreviewStatus.InvalidInput, adapter.Status);
            if (valid) Assert.Equal(PreviewDecision.Accepted, Assert.Single(adapter.Entries).Decision);
            else Assert.Contains(adapter.Issues, p => p.Code == "invalid-movie-metadata");
            var feed = Assert.Single(Feed("{seen: false, retry_failed: false, seen_movies: strict}", $"<{field}>{value}</{field}>").Entries);
            Assert.Equal(valid ? PreviewDecision.Undecided : PreviewDecision.Rejected, feed.Decision);
        }

        [Fact]
        public void MappedFeedIdentifiersAreNotSilentlyTrimmed()
        {
            var entry = Assert.Single(Feed("{rss: {url: 'https://fixture.invalid/feed', other_fields: [{custom_id: imdb_id}]}, seen: false, retry_failed: false, seen_movies: strict}",
                "<custom_id> tt1234567\n</custom_id>").Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Code == "state-MovieIdMissing");
        }

        [Fact]
        public void MovieFilterRunsBeforeContentAndQualityRunsBeforeMovieFilter()
        {
            var report = Run("{seen: false, retry_failed: false, quality: 1080p, seen_movies: strict, content_filter: {strict: true}}", [Entry(decision: EntryState.Accepted)], Empty);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.Contains(entry.Provenance, p => p.Plugin == "quality" && p.Code == "QualityMismatch");
            Assert.DoesNotContain(entry.PotentialActions, action => action.Category == "Rerun");
            var movie = Run("{seen: false, retry_failed: false, seen_movies: strict, content_filter: {strict: true}}", [Entry(decision: EntryState.Accepted)], Empty);
            Assert.Contains(movie.Entries[0].Provenance, p => p.Code == "state-MovieIdMissing");
            Assert.DoesNotContain(movie.Entries[0].PotentialActions, action => action.Category == "Rerun");
        }

        [Fact]
        public void ContentOnlyInspectsAcceptedEntriesAndDefersRerun()
        {
            const string config = "{seen: false, retry_failed: false, content_filter: {require: '*.mkv'}}";
            Assert.Equal(PreviewDecision.Undecided, Assert.Single(Run(config, [Entry(files: ["bad.exe"])]).Entries).Decision);
            var rejected = Assert.Single(Run(config, [Entry(decision: EntryState.Accepted, files: ["bad.exe"])]).Entries);
            Assert.Equal(PreviewDecision.Rejected, rejected.Decision);
            Assert.True(rejected.Provisional);
            Assert.Contains(rejected.PotentialActions, action => action.Category == "Rerun" && action.Status == "Disabled");
            Assert.Contains(rejected.PotentialActions, action => action.Category == "RememberRejection");
            var missing = Assert.Single(Run(config, [Entry(decision: EntryState.Accepted)]).Entries);
            Assert.Equal(PreviewDecision.Accepted, missing.Decision);
            Assert.False(missing.Provisional);
            Assert.Empty(missing.Blockers);
            Assert.Contains(missing.Provenance, p => p.Plugin == "content_filter" && p.Code == "skipped-missing-content-files" && !p.RequiredInputSupplied);
            var strict = Assert.Single(Run("{seen: false, retry_failed: false, content_filter: {strict: true, require: '*.mkv'}}", [Entry(decision: EntryState.Accepted)]).Entries);
            Assert.Equal(PreviewDecision.Rejected, strict.Decision);
            Assert.Contains(strict.Provenance, p => p.Plugin == "content_filter" && p.Code == "ContentMetadataMissing");
        }

        [Fact]
        public void SeriesParsingDoesNotBecomeSeriesFilteringOrAcceptance()
        {
            var parsed = Run("{seen: false, retry_failed: false, series: [{Show: {parse_only: true, identified_by: ep}}]}", [Entry("Show.S01E02.720p")]);
            Assert.True(Assert.Single(parsed.Entries).SeriesIdentified);
            Assert.Equal(PreviewDecision.Undecided, parsed.Entries[0].Decision);
            var full = Run("{seen: false, retry_failed: false, series: [Show], quality: 1080p}", [Entry("Show.S01E02.720p")]);
            Assert.Equal(PreviewDecision.Unsupported, Assert.Single(full.Entries).Decision);
            Assert.DoesNotContain(full.Entries[0].Provenance, p => p.Plugin == "quality" && p.Evaluated);
        }

        [Theory]
        [InlineData("{quality: {private: SECRET}}")]
        [InlineData("{quality: []}")]
        [InlineData("{content_filter: {regexp_mode: true, require: SECRET}}")]
        [InlineData("{seen: {fields: [series_name]}}")]
        [InlineData("{rss: {url: 'https://fixture.invalid', all_entries: false}}")]
        [InlineData("{private_plugin: SECRET}")]
        public void UnsupportedConfigurationNeverPassesThrough(string config)
        {
            var report = Run(config, state: Empty);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Unsupported, entry.Decision);
            Assert.True(entry.Provisional);
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(report));
            Assert.DoesNotContain("private_plugin", JsonSerializer.Serialize(report));
        }

        [Fact]
        public void DownstreamEffectsDoNotHideIndependentQualityRejection()
        {
            var report = Run("{seen: false, retry_failed: false, quality: 1080p, transmission: {password: SECRET}, notify: {via: SECRET}}");
            var entry = Assert.Single(report.Entries);
            Assert.Equal(PreviewDecision.Rejected, entry.Decision);
            Assert.False(entry.Provisional);
            Assert.All(entry.PotentialActions, action => Assert.Equal("Disabled", action.Status));
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(report));
        }

        [Fact]
        public void AmbiguousStateDoesNotYieldPartialSuccessfulEntries()
        {
            // Two failure records of one release: which count applies cannot be told.
            var rows = new[] { new FailureRecord("f1", "Fixture.720p", "https://fixture.invalid/private?key=URL_SECRET", 0, null), new FailureRecord("f2", "Fixture.720p", "https://fixture.invalid/private?key=URL_SECRET", 1, null) };
            var report = Run("{seen: false}", state: new("state", true, failures: rows));
            Assert.Equal(PreviewDecision.Blocked, Assert.Single(report.Entries).Decision);
            Assert.Contains(report.Issues, i => i.Code == "ambiguous-or-missing-state");
        }

        [Fact]
        public void AbortedPipelinePreservesEarlierMissingMetadataDiagnostics()
        {
            var rows = new[] { new FailureRecord("f1", "Fixture.720p", "https://fixture.invalid/private?key=URL_SECRET", 0, null), new FailureRecord("f2", "Fixture.720p", "https://fixture.invalid/private?key=URL_SECRET", 1, null) };
            var report = Run("{seen: false}", [new(null, "url"), Entry()], new("snapshot", true, failures: rows));
            Assert.Equal(new[] { "E1", "E2" }, report.Entries.Select(entry => entry.EntryId));
            Assert.Equal(PreviewDecision.Unsupported, report.Entries[0].Decision);
            Assert.Equal(PreviewDecision.Blocked, report.Entries[1].Decision);
            Assert.Contains(report.Entries[0].Blockers, issue => issue.Code == "missing-title");
            Assert.True(report.Progress.ConfigurationAnalyzed);
            Assert.True(report.Progress.CapturedInputParsed);
            Assert.True(report.Progress.SyntheticStateValidated);
            Assert.False(report.Progress.PipelineEvaluated);
        }

        [Fact]
        public void ProgressDoesNotConflateExpansionInputAndStateReadiness()
        {
            var rejected = Run("{seen: false, retry_failed: false, quality: 1080p}");
            Assert.Equal(new PreviewProgress(true, true, false, false, true), rejected.Progress);
            var incomplete = Run("{}", state: new("snapshot", false));
            Assert.Equal(new PreviewProgress(true, true, true, false, true), incomplete.Progress);
            var missing = DecisionPreviewEngine.Preview("tasks: {fixture: {template: missing}}", new("T1", new([Entry()]), Empty, Clock));
            Assert.False(missing.TemplateExpansionVerified);
            Assert.Equal(new PreviewProgress(true, false, true, false, false), missing.Progress);
            Assert.Contains(missing.Issues, issue => issue.Code == "missing-template-reference");
        }

        [Fact]
        public void CapturedFeedsAreParsedLocallyAndMissingItemsAreDiagnosed()
        {
            var xml = Encoding.UTF8.GetBytes("<rss version='2.0'><channel><item><title>Fixture.720p</title><link>https://fixture.invalid/</link></item><item><link>https://fixture.invalid/missing</link></item></channel></rss>");
            var report = DecisionPreviewEngine.Preview("tasks: {job: {seen: false, retry_failed: false, rss: 'https://fixture.invalid', quality: 1080p}}", new("T1", new(feed: xml), Empty, Clock));
            Assert.Equal(PreviewDecision.Rejected, Assert.Single(report.Entries).Decision);
            Assert.Contains("MissingTitle", report.InputDiagnostics);
        }

        [Theory]
        [InlineData("")]
        [InlineData("<rss>")]
        [InlineData("<!DOCTYPE rss [<!ENTITY external SYSTEM 'file:///PRIVATE_PATH'>]><rss><channel><title>&external;</title></channel></rss>")]
        public void EmptyMalformedAndExternalEntityFeedsFailClosed(string xml)
        {
            var report = DecisionPreviewEngine.Preview("tasks: {job: {seen: false, retry_failed: false}}",
                new("T1", new(feed: Encoding.UTF8.GetBytes(xml)), Empty, Clock));
            Assert.Equal(PreviewStatus.InvalidInput, report.Status);
            Assert.Empty(report.Entries);
            Assert.DoesNotContain("PRIVATE_PATH", JsonSerializer.Serialize(report));
        }

        [Fact]
        public void MissingCapturedMetadataIsExplicitAndDoesNotRenumberValidIds()
        {
            var report = Run("{seen: false, retry_failed: false}", [new(null, "url"), Entry(), new("title", null)]);
            Assert.Equal(new[] { "E1", "E2", "E3" }, report.Entries.Select(e => e.EntryId));
            Assert.Equal(PreviewDecision.Unsupported, report.Entries[0].Decision);
            Assert.Equal(PreviewDecision.Undecided, report.Entries[1].Decision);
            Assert.Equal(PreviewDecision.Unsupported, report.Entries[2].Decision);
        }

        [Fact]
        public void MalformedCyclicDuplicateAndOversizedInputsFailClosed()
        {
            foreach (var yaml in new[] { "tasks: {a: {rss: x, rss: y}}", "tasks: {a: {rss: &a [*a]}}", "tasks: [", "tasks: {a: !include PRIVATE}" })
                Assert.Empty(DecisionPreviewEngine.Preview(yaml, new("T1", new([Entry()]), Empty, Clock)).Entries);
            Assert.Throws<InvalidDataException>(() => PreviewInputJson.ReadInput("{\"profile\":\"captured-preview-v1\",\"entries\":[],\"entries\":[]}"));
            Assert.Throws<InvalidDataException>(() => PreviewInputJson.ReadInput("{\"profile\":\"captured-preview-v1\",\"entries\":[],\"secret\":true}"));
            Assert.Throws<InvalidDataException>(() => PreviewInputJson.ReadState("{\"profile\":\"synthetic-preview-state-v1\"}"));
            Assert.Throws<InvalidDataException>(() => PreviewInputJson.Clock("2026-10-24T12:00:00"));
            var request = new DecisionPreviewRequest("T1", new([Entry()]), Empty, Clock);
            Assert.Empty(DecisionPreviewEngine.Preview(new string('a', 1_048_577), request).Entries);
            Assert.Equal(PreviewStatus.Cancelled, DecisionPreviewEngine.Preview("tasks: {demo: {}}", request, cancellation: new(true)).Status);
            Assert.Equal(PreviewStatus.LimitExceeded, DecisionPreviewEngine.Preview("tasks: {demo: {}}", request, new(MaxWork: 1)).Status);
        }

        [Fact]
        public void ReportsAreDeterministicAndNeverContainPrivateFieldsOrIdentifiers()
        {
            var config = "tasks: {PRIVATE_TASK: {template: PRIVATE_TEMPLATE, seen: false, retry_failed: false}}\ntemplates: {PRIVATE_TEMPLATE: {quality: 1080p, transmission: {password: PASSWORD_SECRET}}}";
            var request = new DecisionPreviewRequest("T1", new([new("PRIVATE_TITLE.720p", "https://PRIVATE_HOST/?passkey=URL_SECRET", files: ["PRIVATE_PATH"], metadata: new Dictionary<string, StateAtom> { ["guid"] = StateAtom.From("GUID_SECRET") })]), Empty, Clock);
            var report = JsonSerializer.Serialize(DecisionPreviewEngine.Preview(config, request));
            Assert.Equal(report, JsonSerializer.Serialize(DecisionPreviewEngine.Preview(config, request)));
            foreach (var secret in new[] { "PRIVATE_TASK", "PRIVATE_TEMPLATE", "PASSWORD_SECRET", "PRIVATE_TITLE", "PRIVATE_HOST", "URL_SECRET", "PRIVATE_PATH", "GUID_SECRET" })
                Assert.DoesNotContain(secret, report);
        }

        [Fact]
        public void CliOnlyWritesNewPrivateReportAndDoesNotUseNetworkOrDatabases()
        {
            var root = Path.Combine(Path.GetTempPath(), "flexget-decision-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try
            {
                var source = Path.Combine(root, "copy.yml"); var input = Path.Combine(root, "input.json"); var state = Path.Combine(root, "state.json"); var target = Path.Combine(root, "report.json");
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                File.WriteAllText(source, $"tasks: {{PRIVATE_TASK: {{seen: false, retry_failed: false, rss: 'http://127.0.0.1:{port}/?secret=TOKEN_SECRET', quality: 1080p, transmission: {{password: PASSWORD_SECRET}}}}}}");
                File.WriteAllText(input, "{\"profile\":\"captured-preview-v1\",\"entries\":[{\"title\":\"PRIVATE_TITLE.720p\",\"url\":\"http://127.0.0.1:1/?private=URL_SECRET\"}]}");
                File.WriteAllText(state, "{\"profile\":\"synthetic-preview-state-v1\",\"complete\":true}");
                var sources = new[] { source, input, state }; var before = sources.Select(p => SHA256.HashData(File.ReadAllBytes(p))).ToArray();
                string[] Args(string output) => ["--config-copy", source, "--input", input, "--state", state, "--task", "T1", "--clock", "2026-10-24T12:00:00Z", "--report", output];
                using var stdout = new StringWriter(); using var stderr = new StringWriter();
                Assert.Equal(0, DecisionPreviewCommand.Run(Args(target), stdout, stderr));
                var payload = File.ReadAllText(target);
                foreach (var secret in new[] { "PRIVATE_TASK", "PRIVATE_TITLE", "TOKEN_SECRET", "PASSWORD_SECRET", "URL_SECRET", root })
                    Assert.DoesNotContain(secret, payload + stdout + stderr);
                Assert.False(listener.Pending());
                Assert.Equal(4, Directory.GetFiles(root).Length);
                for (int i = 0; i < sources.Length; i++) Assert.Equal(before[i], SHA256.HashData(File.ReadAllBytes(sources[i])));
                Assert.Equal(1, DecisionPreviewCommand.Run(Args(target), stdout, stderr));
                Assert.Equal(payload, File.ReadAllText(target));
                foreach (var output in sources) Assert.Equal(1, DecisionPreviewCommand.Run(Args(output), stdout, stderr));
                Assert.Equal(1, DecisionPreviewCommand.Run(Args(Path.Combine(root, "child", "..", "new.json")), stdout, stderr));
                Assert.Equal(1, DecisionPreviewCommand.Run(Args(Path.Combine(root, "cancelled.json")), stdout, stderr, new(true)));
                var safeReferences = typeof(DecisionPreviewEngine).Assembly.GetReferencedAssemblies().Select(a => a.Name!);
                Assert.DoesNotContain("System.Net.Http", safeReferences);
                Assert.DoesNotContain("FlexGet.Persistence", safeReferences);
                Assert.DoesNotContain("FlexGet.Api", safeReferences);
            }
            finally { listener.Stop(); Directory.Delete(root, true); }
        }
    }
}
