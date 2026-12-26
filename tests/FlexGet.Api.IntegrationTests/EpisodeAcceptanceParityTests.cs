using FlexGet.Api.Import;
using FlexGet.Api.State;
using FlexGet.Core.Execution;
using FlexGet.StatefulCompatibility;
using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeAcceptanceCompatibilityTests
{
    private static JsonElement[] Corpus(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file + "-cases.json")));
        return document.RootElement.EnumerateArray().Select(c => c.Clone()).ToArray();
    }

    public static TheoryData<string, int> OtherPinnedHistories()
    {
        var data = new TheoryData<string, int>();
        foreach (var file in new[] { "episode-acceptance", "episode-tracking" })
            for (int i = 0; i < Corpus(file).GroupBy(c => c.GetProperty("snapshot").GetRawText()).Count(); i++)
                data.Add(file, i);
        return data;
    }

    [Theory, MemberData(nameof(OtherPinnedHistories))]
    public void ParityAlsoChecksTheOriginalAcceptanceAndTrackingCorpora(string file, int group)
    {
        var cases = Corpus(file).GroupBy(c => c.GetProperty("snapshot").GetRawText()).ElementAt(group).ToArray();
        var releases = cases[0].GetProperty("snapshot").GetProperty("releases").EnumerateArray()
            .Select(r => new Release(r.GetProperty("quality").GetString()!, r.GetProperty("proper").GetInt32(),
                r.GetProperty("downloaded").GetBoolean(), r.GetProperty("identifier").GetString()!)).ToArray();
        using var fixture = new Fixture(("Show", releases));
        Assert.Equal(LegacyImportOutcome.Completed, fixture.Import().Outcome);
        var verified = fixture.Verified();
        var native = fixture.Native("Show");
        foreach (var c in cases)
        {
            var candidates = c.GetProperty("entries").EnumerateArray().Select(e => Candidate(e.GetProperty("id").GetString()!,
                "Show", e.GetProperty("title").GetString()!, e.GetProperty("quality").GetString()!,
                e.GetProperty("proper").GetInt32())).ToArray();
            var options = new EpisodeAcceptanceOptions(c.GetProperty("upgrade").GetBoolean(), c.GetProperty("propers").GetBoolean());
            var expected = c.GetProperty("expected").GetProperty("items").EnumerateArray().Select(i =>
                (i.GetProperty("id").GetString()!, i.GetProperty("decision").GetString()!, i.GetProperty("reason").GetString()!)).ToArray();
            foreach (var snapshot in new[] { verified.Snapshot, native })
            {
                var evaluated = EpisodeAcceptanceEvaluator.Evaluate(candidates, snapshot, options);
                Assert.Equal(StateStatus.Completed, evaluated.Status);
                Assert.Equal(expected, evaluated.Items.Select(i => (i.Id, i.Decision.ToString(), i.Reason.ToString())));
            }
            var result = EpisodeAcceptanceParity.Compare(fixture.Store, Owner, fixture.Ordered("Show").Series!.Id,
                verified, candidates, options);
            Assert.Equal(AcceptanceParityStatus.Matched, result.Status);
            Assert.Equal((candidates.Length, candidates.Length, 0), (result.Compared, result.Matching, result.Differing));
        }
    }

    [Theory, MemberData(nameof(Histories))]
    public void ParityRunnerChecksEveryPinnedDecisionAndReason(string history)
    {
        using var fixture = Imported(history);
        var verified = fixture.Verified();
        int comparisons = 0;
        foreach (var c in Pinned().Where(c => c.GetProperty("history").GetString() == history))
        {
            var candidates = c.GetProperty("entries").EnumerateArray().Select(e => Candidate(e.GetProperty("id").GetString()!,
                "Show", e.GetProperty("title").GetString()!, e.GetProperty("quality").GetString()!,
                e.GetProperty("proper").GetInt32())).ToArray();
            var options = new EpisodeAcceptanceOptions(c.GetProperty("upgrade").GetBoolean(), c.GetProperty("propers").GetBoolean());
            var expected = c.GetProperty("expected").GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("id").GetString()!, i.GetProperty("decision").GetString()!, i.GetProperty("reason").GetString()!)).ToArray();
            foreach (var snapshot in new[] { verified.Snapshot, fixture.Native("Show") })
            {
                var evaluated = EpisodeAcceptanceEvaluator.Evaluate(candidates, snapshot, options);
                Assert.Equal(StateStatus.Completed, evaluated.Status);
                Assert.Equal(expected, evaluated.Items.Select(i => (i.Id, i.Decision.ToString(), i.Reason.ToString())));
            }
            var result = EpisodeAcceptanceParity.Compare(fixture.Store, Owner, fixture.Ordered("Show").Series!.Id,
                verified, candidates, options);
            Assert.Equal((AcceptanceParityStatus.Matched, StateStatus.Completed, StateStatus.Completed,
                candidates.Length, candidates.Length, 0),
                (result.Status, result.LegacyStatus, result.NativeStatus, result.Compared, result.Matching, result.Differing));
            Assert.Empty(result.Differences);
            comparisons++;
        }
        Assert.Equal(44, comparisons);
    }

    [Theory]
    [InlineData("DELETE FROM native_history_ordering", "OrderingUnknown")]
    [InlineData("DELETE FROM native_release_occurrence WHERE source_release_id=1", "OrderingUnknown")]
    [InlineData("DELETE FROM native_episode_history WHERE proper_count=1", "OrderingInconsistent")]
    [InlineData("UPDATE native_episode_history SET quality='nonsense'; UPDATE native_release_occurrence SET quality='nonsense'", "OrderingInconsistent")]
    public void ParityRefusesMissingAndInconsistentEvidence(string sql, string expected)
    {
        using var fixture = Imported("original-proper");
        fixture.State(sql);
        var result = fixture.Compare();
        Assert.Equal(AcceptanceParityStatus.NativeUnavailable, result.Status);
        Assert.Equal(expected, result.OrderingStatus.ToString());
        Assert.Equal(0, result.Compared);
        Assert.Null(result.NativeStatus);
    }

    [Fact]
    public void ParityRefusesMigratedAndStaleOrderingAuthority()
    {
        using var fixture = Imported("original-proper");
        Downgrade(fixture);
        fixture.Reopen();
        Assert.Equal(NativeOrderingStatus.OrderingUnknown, fixture.Compare().OrderingStatus);
        fixture.Import();
        var series = fixture.Ordered("Show").Series!.Id;
        var run = fixture.Store.StartImportRun(Owner).Id;
        fixture.Store.VerifyImportSeries(Owner, run, series);
        fixture.Store.FinishImportRun(Owner, run, NativeStateStore.ImportStatusCompleted);
        fixture.Store.MarkHistoryComplete(Owner, series, run);
        Assert.Equal(NativeOrderingStatus.OrderingUnknown, fixture.Compare().OrderingStatus);
    }

    [Fact]
    public void ParityReportsExactPrivateFixtureMismatchAndBoundsDiagnostics()
    {
        using var fixture = Imported("original-proper-original");
        // A private, internally consistent native fixture now ends with the proper.
        // Legacy bytes stay unchanged; this is deliberately not an importer repair.
        fixture.State("DELETE FROM native_release_occurrence WHERE source_release_id=3");
        var candidates = new[] {
            Candidate("E1", "Show", "Show S01E01 720p PROPER", "720p", 1),
            Candidate("E2", "Show", "Show S01E01 1080p", "1080p", 0) };
        var result = fixture.Compare(candidates);
        Assert.Equal((AcceptanceParityStatus.Mismatched, 2, 1, 1),
            (result.Status, result.Compared, result.Matching, result.Differing));
        Assert.Equal(new AcceptanceDifference(1, EntryState.Accepted, StateReason.Proper,
            EntryState.Rejected, StateReason.QualityDownloaded, "decision-or-reason"), Assert.Single(result.Differences));
        var bounded = fixture.Compare(candidates, maxDifferences: 0);
        Assert.Equal(1, bounded.Differing);
        Assert.Empty(bounded.Differences);
        Assert.DoesNotContain("Show", result.ToString());
        Assert.Equal([0, 1, 0], fixture.Legacy("Show").Releases.Select(r => r.ProperCount));
    }

    [Fact]
    public void ParityRejectsCrossOwnerCrossSeriesAndCandidateConfiguration()
    {
        using var fixture = new Fixture(("Show", HistoryOf("original")), ("Other", HistoryOf("proper-original")));
        fixture.Import();
        Assert.Equal("identity-not-associated", fixture.Compare(owner: "owner-2").Reason);
        Assert.Equal("identity-not-associated", fixture.Compare(seriesId: fixture.Ordered("Other").Series!.Id).Reason);
        var wrong = fixture.Compare([Candidate("E1", "Other", "Other S01E01 720p", "720p", 0)]);
        Assert.Equal(AcceptanceParityStatus.Unsupported, wrong.Status);
        Assert.Equal(StateStatus.Unsupported, wrong.LegacyStatus);
        Assert.Equal(StateStatus.Unsupported, wrong.NativeStatus);
        Assert.Equal(0, wrong.Compared);
    }

    [Fact]
    public void ParityAcceptsVerifiedAliasAndRefusesAmbiguousLegacyAlias()
    {
        using var fixture = new Fixture(("Show", HistoryOf("original")), ("Other", HistoryOf("none")));
        fixture.Execute("INSERT INTO series_alternate_names VALUES(1,'Alias','alias',1)");
        fixture.Import();
        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare(name: "Alias").Status);
        fixture.Execute("INSERT INTO series_alternate_names VALUES(2,'Alias','alias',2)");
        Assert.Equal(AcceptanceParityStatus.LegacyUnavailable, fixture.Compare(name: "Alias").Status);
    }

    /// <summary>
    /// Parity compares decisions. It needs an ordered history and no source identity, so it
    /// compares in every state that withholds source evidence.
    /// </summary>
    [Theory]
    [InlineData("version-four", "source-evidence-unknown")]
    [InlineData("unknown-titles", "release-title-unknown")]
    [InlineData("adopted-changed-source", "source-adoption-unverified")]
    [InlineData("retained-occurrence", "retained-occurrence-not-in-source")]
    [InlineData("contradicted", "source-generation-contradicted")]
    public void ParityNeedsNoTitleEvidence(string situation, string refusal)
    {
        using var fixture = new Fixture(("Show", HistoryOf("original-proper-original")), ("Other", HistoryOf("original")));
        if (situation == "unknown-titles") fixture.Execute("UPDATE episode_releases SET title=NULL");
        if (situation == "retained-occurrence") fixture.Add(100, new("1080p", 0, false));
        fixture.Import();
        if (situation is "version-four" or "adopted-changed-source")
        {
            fixture.State("DROP TABLE native_release_event; DROP TABLE native_event_checkpoint; DROP TABLE native_source_generation; DROP TABLE native_release_title; DROP TABLE native_series_source;" +
                "UPDATE native_schema_meta SET version=4");
            fixture.Reopen();
        }
        // The last release row is of the other series.
        const string retitleOther = "UPDATE episode_releases SET title='changed' WHERE id=(SELECT MAX(id) FROM episode_releases)";
        if (situation is "adopted-changed-source" or "contradicted") fixture.Execute(retitleOther);
        if (situation == "retained-occurrence") fixture.Execute("DELETE FROM episode_releases WHERE id=100");
        if (situation is "adopted-changed-source" or "contradicted" or "retained-occurrence") fixture.Import();

        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare().Status);
        var series = fixture.Store.ResolveSeries(Owner, "Show")!.Id;
        Assert.Equal(refusal, fixture.Store.SourceEvidence(Owner, series).Refusal);
        Assert.Equal(NativeOrderingStatus.Ordered, fixture.Store.OrderedHistory(Owner, series).Status);
    }

    [Fact]
    public void ParityAndImportedOrderIgnoreNativeReleaseEvents()
    {
        using var fixture = Imported("original-proper-original");
        var series = fixture.Store.ResolveSeries(Owner, "Show")!.Id;
        var ordered = fixture.Store.OrderedHistory(Owner, series).Releases.ToArray();
        var digest = fixture.Store.SourceEvidence(Owner, series).Digest;
        foreach (var kind in new[] { "observed", "handed-off" })
            Assert.True(fixture.Store.ProjectRelease(Owner, "L1", new(kind, "run", "E1", 1, "Show", "Show", "S01E09",
                "720p", 0, new string('a', 64))));

        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare().Status);
        Assert.Equal(ordered, fixture.Store.OrderedHistory(Owner, series).Releases);
        Assert.Equal(digest, fixture.Store.SourceEvidence(Owner, series).Digest);
    }

    [Fact]
    public void ParityRefusesDamagedNativeCanonicalAliasCollision()
    {
        using var fixture = new Fixture(("Show", HistoryOf("original")), ("Other", HistoryOf("none")));
        fixture.Import();
        var other = fixture.Ordered("Other").Series!.Id;
        fixture.State($"INSERT INTO native_series_alias VALUES('private-alias','{Owner}','{other}','Show','show')");
        Assert.Equal("identity-not-associated", fixture.Compare().Reason);
    }

    [Fact]
    public void ParityIsReadOnlyAndHandlesReimportsAppendedRowsIncompleteAndLimits()
    {
        using var fixture = Imported("original-proper");
        var before = VersionThreeTables.Concat(["native_release_occurrence", "native_history_ordering"])
            .SelectMany(fixture.Table).ToArray();
        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare().Status);
        Assert.Equal(before, VersionThreeTables.Concat(["native_release_occurrence", "native_history_ordering"]).SelectMany(fixture.Table));
        Assert.Equal(AcceptanceParityStatus.Cancelled, fixture.Compare(cancellation: new(true)).Status);
        Assert.Equal(AcceptanceParityStatus.LimitExceeded, fixture.Compare(maxRecords: 1).Status);
        Assert.Equal(AcceptanceParityStatus.LimitExceeded, fixture.Compare(maxRecords: 4097).Status);
        fixture.Import();
        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare().Status);
        fixture.Add(3, new("720p", 0, true));
        fixture.Import();
        Assert.Equal(AcceptanceParityStatus.Matched, fixture.Compare().Status);
        fixture.Store.MarkHistoryIncomplete(Owner, fixture.Ordered("Show").Series!.Id);
        Assert.Equal(NativeOrderingStatus.HistoryNotComplete, fixture.Compare().OrderingStatus);
        fixture.Execute("UPDATE episode_releases SET quality='nonsense' WHERE id=1");
        Assert.Equal(AcceptanceParityStatus.LegacyUnavailable, fixture.Compare().Status);
    }

    [Fact]
    public void ParityNeverMatchesSeasonPackRefusalsOrDifferingEvaluationStatuses()
    {
        using var fixture = Imported("original");
        fixture.Store.SetSeriesIdentification(Owner, fixture.Ordered("Show").Series!.Id, "date");
        Assert.Equal(AcceptanceParityStatus.NativeUnavailable, fixture.Compare().Status);
        fixture.Store.SetSeriesIdentification(Owner, fixture.Store.ResolveSeries(Owner, "Show")!.Id, "ep");
        fixture.Execute("INSERT INTO series_seasons VALUES(1,'S02','season_pack',2,1); INSERT INTO season_releases VALUES(1,1,'720p',0,1,'t',NULL)");
        fixture.Import();
        Assert.Equal(AcceptanceParityStatus.LegacyUnavailable, fixture.Compare().Status);
    }

    [Fact]
    public void ParityReportsEvaluationStatusDifferenceWithoutCallingItAMatch()
    {
        using var fixture = Imported("original");
        fixture.Store.RecordSeason(Owner, fixture.Ordered("Show").Series!.Id, 2, true, "private-fixture");
        var result = fixture.Compare();
        Assert.Equal(AcceptanceParityStatus.Unsupported, result.Status);
        Assert.Equal(StateStatus.Completed, result.LegacyStatus);
        Assert.Equal(StateStatus.Unsupported, result.NativeStatus);
        Assert.Equal("evaluation-status-differs", result.Reason);
        Assert.Equal(0, result.Compared);
    }

    [Fact]
    public void ParityComparesReasonsEvenWhenBothDecisionsReject()
    {
        using var fixture = Imported("original-proper");
        fixture.Store.SetSeriesBegin(Owner, fixture.Ordered("Show").Series!.Id, "S02E01");
        var result = fixture.Compare();
        Assert.Equal(AcceptanceParityStatus.Mismatched, result.Status);
        Assert.Equal(new AcceptanceDifference(1, EntryState.Rejected, StateReason.QualityDownloaded,
            EntryState.Rejected, StateReason.BeforeBegin, "decision-or-reason"), Assert.Single(result.Differences));
    }

    [Fact]
    public void ParityPreservesTheVerifiedStoredBeginAndCompletedRejections()
    {
        using var fixture = new Fixture(("Show", HistoryOf("original")));
        fixture.Execute("INSERT INTO series_episodes VALUES(2,'S02E01',2,1,'ep',1); UPDATE series SET begin_episode_id=2");
        fixture.Import();
        Assert.Equal("S02E01", fixture.Verified().Snapshot!.BeginIdentifier);
        Assert.Equal("S02E01", fixture.Native("Show").BeginIdentifier);
        var result = fixture.Compare();
        Assert.Equal(AcceptanceParityStatus.Matched, result.Status);
        Assert.Equal(StateStatus.Completed, result.LegacyStatus);
        Assert.Equal(StateStatus.Completed, result.NativeStatus);
    }

    [Theory]
    [InlineData(null, "S02E01")]
    [InlineData("S02E01", "S01E01")]
    public void ParityAppliesTheConfiguredBeginToBothSides(string? stored, string configured)
    {
        using var fixture = new Fixture(("Show", HistoryOf("original")));
        if (stored is not null)
            fixture.Execute($"INSERT INTO series_episodes VALUES(2,'{stored}',2,1,'ep',1); UPDATE series SET begin_episode_id=2");
        fixture.Import();
        fixture.ConfiguredBegin = configured;
        Assert.Equal(configured, fixture.Verified().Snapshot!.BeginIdentifier);
        var result = fixture.Compare();
        Assert.Equal((AcceptanceParityStatus.Matched, 1, 0), (result.Status, result.Matching, result.Differing));
        // The override is an input of the comparison; the stored evidence keeps its own begin.
        Assert.Equal(stored, fixture.Native("Show").BeginIdentifier);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParityCoversEveryEpisodeOfSeveralSeries(bool interleaved)
    {
        var releases = new Release[] {
            new("720p", 0, true), new("720p", 0, true, "S01E02"), new("720p", 1, true),
            new("1080p", 0, false, "S01E02"), new("720p", 0, true) };
        using var fixture = new Fixture(interleaved, ("Show", releases), ("Other", releases.Reverse().ToArray()));
        fixture.Import();
        foreach (var name in new[] { "Show", "Other" })
            foreach (var episode in new[] { "S01E01", "S01E02", "S01E03" })
            {
                var candidates = new[] {
                    Candidate("E1", name, $"{name} {episode} 720p", "720p", 0),
                    Candidate("E2", name, $"{name} {episode} 720p PROPER", "720p", 1),
                    Candidate("E3", name, $"{name} {episode} 1080p", "1080p", 0) };
                foreach (var order in new[] { candidates, candidates.Reverse().ToArray() })
                {
                    var result = fixture.Compare(order, name);
                    Assert.Equal((AcceptanceParityStatus.Matched, 3, 3, 0),
                        (result.Status, result.Compared, result.Matching, result.Differing));
                }
            }
    }

    [Fact]
    public void ParityDoesNotCallAnEmptyCandidateListALimit()
    {
        using var fixture = Imported("original");
        var result = fixture.Compare([]);
        Assert.Equal((AcceptanceParityStatus.Unsupported, StateStatus.InvalidInput, StateStatus.InvalidInput, 0),
            (result.Status, result.LegacyStatus, result.NativeStatus, result.Compared));
        Assert.Equal(AcceptanceParityStatus.LimitExceeded,
            fixture.Compare([.. Enumerable.Repeat(Candidate("E1", "Show", "Show S01E01 720p", "720p", 0), 257)]).Status);
    }

    [Fact]
    public void ParityRefusesUnreadableLegacyIdentityWithSafeDiagnostics()
    {
        using var fixture = Imported("original");
        fixture.Execute("DROP TABLE series");
        var result = fixture.Compare();
        Assert.Equal(AcceptanceParityStatus.LegacyUnavailable, result.Status);
        Assert.Equal("legacy-read-unavailable", result.Reason);
        Assert.Null(result.NativeStatus);
    }

    [Fact]
    public void ParityRefusesUnrepresentableCanonicalIdentityWithoutEchoingCallerText()
    {
        using var fixture = new Fixture(("Shöw", HistoryOf("original")));
        fixture.Execute("INSERT INTO series_alternate_names VALUES(1,'Alias','alias',1)");
        var result = EpisodeAcceptanceParity.Compare(fixture.Store, Owner, "private-path-marker", fixture.Verified("Alias"),
            [Candidate("E1", "Alias", "Alias S01E01 720p", "720p", 0)], new());
        Assert.Equal(AcceptanceParityStatus.Unsupported, result.Status);
        Assert.Equal("identity-or-input-unsupported", result.Reason);
        Assert.DoesNotContain("private-path-marker", result.ToString());
    }
}
