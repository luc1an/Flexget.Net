using FlexGet.Core.Execution;
using FlexGet.Quality;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests;

public sealed class SequenceEvaluationTests
{
    private static EpisodeDecisionCandidate Candidate(string id, string token, string quality = "720p")
    {
        var parsed = OfflineSeriesParser.Parse($"Orbit.{token}.{quality}", "Orbit", new(SeriesIdentification.Sequence)).Value!;
        return new(id, parsed, parsed.Quality, parsed.ProperCount);
    }

    private static EpisodeHistoryRecord Release(string id, string number, int proper = 0, bool held = true, string quality = "720p") =>
        new(id, number, OfflineQuality.ParseTitle(quality).Value!, proper, held);

    [Theory]
    [InlineData("009", "10", StateReason.BeforeBegin)]
    [InlineData("010", "10", StateReason.FirstMatch)]
    [InlineData("011", "10", StateReason.FirstMatch)]
    [InlineData("100", "10", StateReason.FirstMatch)]
    [InlineData("000", null, StateReason.TrackingBeforeDefaultBegin)]
    public void TrackingUsesBeginAndKeepsEarlierUnseenEpisodes(string token, string? begin, StateReason reason)
    {
        var history = new EpisodeAcceptanceSnapshot("Orbit", true, begin is null, true, [Release("R1", "20")], begin, "sequence");
        var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate("E1", token)], history, new());
        Assert.Equal(StateStatus.Completed, result.Status);
        Assert.Equal(reason, Assert.Single(result.Items).Reason);
    }

    [Theory]
    [InlineData(2, 0, true, true, false, "720p", "010v2", StateReason.Proper)]
    [InlineData(0, 2, true, true, false, "720p", "010v2", StateReason.QualityDownloaded)]
    [InlineData(0, 1, true, true, false, "720p", "010v2", StateReason.QualityDownloaded)]
    [InlineData(0, 0, true, false, false, "720p", "010v2", StateReason.QualityDownloaded)]
    [InlineData(0, 0, true, true, true, "1080p", "010", StateReason.Upgrade)]
    [InlineData(0, 0, true, true, false, "1080p", "010", StateReason.AlreadyDownloaded)]
    [InlineData(0, 0, true, true, true, "480p", "010", StateReason.WorseQuality)]
    [InlineData(0, 0, false, true, false, "720p", "010", StateReason.FirstMatch)]
    public void DownloadedBranchesRespectSourceOrder(int first, int last, bool held, bool propers, bool upgrade, string quality, string token, StateReason reason)
    {
        var history = new EpisodeAcceptanceSnapshot("Orbit", true, true, true,
            [Release("R1", "10", first, held), Release("R2", "10", last, held)], identification: "sequence");
        var result = EpisodeAcceptanceEvaluator.Evaluate([Candidate("E1", token, quality)], history, new(upgrade, propers));
        Assert.Equal(StateStatus.Completed, result.Status);
        Assert.Equal(reason, Assert.Single(result.Items).Reason);
    }

    [Fact]
    public void BatchCompetesUnderOneCanonicalIdentity()
    {
        var first = Candidate("E1", "010");
        var proper = Candidate("E2", "010v2");
        Assert.Equal(first.Parsed.PackIdentifier, proper.Parsed.PackIdentifier);
        var history = new EpisodeAcceptanceSnapshot("Orbit", true, false, true, [], "1", "sequence");
        var result = EpisodeAcceptanceEvaluator.Evaluate([first, proper, Candidate("E3", "010", "1080p")], history, new());
        Assert.Equal([StateReason.Nuked, StateReason.FirstMatch, StateReason.None], result.Items.Select(x => x.Reason));
        Assert.Equal(StateStatus.Unsupported, EpisodeAcceptanceEvaluator.Evaluate([first, Candidate("E4", "011")], history, new()).Status);
    }

    [Fact]
    public void MixedAndIncompleteHistoryCannotProduceDecisions()
    {
        var candidate = Candidate("E1", "010");
        var mixed = new EpisodeAcceptanceSnapshot("Orbit", true, true, true, [Release("R1", "S01E10")], identification: "sequence");
        var missing = new EpisodeAcceptanceSnapshot("Orbit", false, false, true, [], "1", "sequence");
        Assert.Empty(EpisodeAcceptanceEvaluator.Evaluate([candidate], mixed, new()).Items);
        Assert.Equal(StateStatus.MissingState, EpisodeAcceptanceEvaluator.Evaluate([candidate], missing, new()).Status);
    }

    [Theory]
    [InlineData("010", "720p", EntryState.Rejected)]
    [InlineData("010v2", "720p", EntryState.Accepted)]
    [InlineData("010", "1080p", EntryState.Accepted)]
    public void FilesystemEvidenceUsesCanonicalNumbersAndRespectsQualityAndProper(string token, string quality, EntryState expected)
    {
        var disk = Candidate("F1", "010");
        var input = Candidate("E1", token, quality);
        var state = new SyntheticState("inventory", true, existing: [new("F1", "orbit", disk.Parsed)]);
        var rules = StateRuleCompiler.Compile("""{"profile":"synthetic-state-v1","task":"T1","early_order":"seen-first","exists_policy":"better"}""").Rules!;
        var result = SyntheticStateEvaluator.Evaluate(StatePlugin.ExistsSeries, rules, state,
            [new StateEntry("E1", new Dictionary<string, StateAtom>
            {
                ["title"] = StateAtom.From("Orbit"),
                ["url"] = StateAtom.From("fixture"),
                ["original_url"] = StateAtom.From("fixture")
            }, EntryState.Accepted, seriesKey: "orbit", parsed: input.Parsed)],
            DateTimeOffset.UnixEpoch);
        Assert.Equal(StateStatus.Completed, result.Status);
        Assert.Equal(expected, Assert.Single(result.Decisions).After);
    }
}
