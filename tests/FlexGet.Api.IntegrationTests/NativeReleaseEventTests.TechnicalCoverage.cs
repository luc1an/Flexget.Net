using System.Text.Json;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    // A server-owned synthetic archive. Client dispositions do not produce this evidence.
    private sealed class SyntheticCoverageArchive : IHistoricalTechnicalCoverage, IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), "s91-coverage-" + Guid.NewGuid().ToString("N") + ".json");
        private readonly string[] channels;
        internal SyntheticCoverageArchive(params string[] channels)
        {
            this.channels = channels.Length == 0 ? HistoricalBaselines.Channels : channels;
            File.WriteAllText(path, "{\"scope\":\"Fresh\",\"priorAcquisitions\":[],\"availability\":\"available\"}");
        }
        internal void Contradicted() => File.WriteAllText(path, "{\"scope\":\"Fresh\",\"priorAcquisitions\":[\"synthetic\"],\"availability\":\"available\"}");
        internal void Unavailable() => File.WriteAllText(path, "{\"scope\":\"Fresh\",\"priorAcquisitions\":[],\"availability\":\"temporarily-unavailable\"}");
        public TechnicalCoverage[] Inspect(string owner, string seriesId, string[] names, DateTimeOffset cutoff, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var bytes = File.ReadAllBytes(path);
            using var document = JsonDocument.Parse(bytes);
            Assert.Contains("fresh", names);
            Assert.Equal("Fresh", document.RootElement.GetProperty("scope").GetString());
            var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            return channels.Select(channel => new TechnicalCoverage(channel, "technical",
                document.RootElement.GetProperty("availability").GetString()!, "Fresh acquisitions strictly before cutoff", cutoff,
                fingerprint, ["synthetic-independent-archive"], ["complete-synthetic-channel-reviewed"],
                document.RootElement.GetProperty("priorAcquisitions").GetArrayLength() == 0 ? [] : ["prior-acquisition"])).ToArray();
        }
        public void Dispose() => File.Delete(path);
    }

    [Fact]
    public async Task Stage2_FullyTechnicalBaselineRequiresIndependentServerCoverageAndRetainsItsFingerprint()
    {
        using var archive = new SyntheticCoverageArchive();
        await using var h = await RegistrationHarness(technical: archive);
        SeedRegistrationActivity(h, includeHistoricalManual: false);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var proposal = BaselineInput(h) with { Exclusions = [] };
        proposal = proposal with { Coverage = proposal.Coverage.Select(c => c with { Disposition = "technical", SufficientKnowledge = false,
            KnowledgeBasis = "", Statement = "", TechnicalLimitation = "", References = ["synthetic-independent-archive"] }).ToArray() };
        var before = RegistrationFacts(h);
        var revision = await PreviewBaseline(h, proposal);
        await Baselines(h).Confirm(h.Owner, new(proposal, revision, "fully-technical", true), default);
        var audit = JsonSerializer.Deserialize<BaselineAudit>(h.Store.Baseline(h.Owner, proposal.SeriesId)!.Body, HistoricalBaselines.Json)!;
        Assert.False(audit.DependsOnAttestation);
        Assert.Equal(6, audit.TechnicalSources!.Length);
        Assert.All(audit.TechnicalSources, s => Assert.Equal(64, s.Fingerprint.Length));
        Assert.Equal(before, RegistrationFacts(h));
        Assert.Null(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, proposal.SeriesId, default));
        archive.Unavailable();
        Assert.NotNull(HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, proposal.SeriesId, default));
        await Baselines(h).Reassess(h.Owner, proposal.SeriesId, default);
        Assert.NotEmpty(h.Store.BaselineInvalidations(h.Owner, proposal.SeriesId));
        Assert.Equal(NativeHistoryState.InitializedEmpty, h.Store.ReadHistoryState(h.Owner, proposal.SeriesId));
        Assert.Equal(audit, JsonSerializer.Deserialize<BaselineAudit>(h.Store.Baseline(h.Owner, proposal.SeriesId)!.Body, HistoricalBaselines.Json)! with
        { Proposal = audit.Proposal, Names = audit.Names, Tasks = audit.Tasks, TechnicalFindings = audit.TechnicalFindings, TechnicalSources = audit.TechnicalSources, Channels = audit.Channels });
    }

    [Fact]
    public async Task Stage2_AttestationCannotBypassAnAvailableTechnicalProviderFailure()
    {
        using var archive = new SyntheticCoverageArchive();
        await using var h = await RegistrationHarness(technical: archive);
        SeedRegistrationActivity(h);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, "Fresh")).Status);
        var p = BaselineInput(h);
        archive.Unavailable();
        var preview = JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, p, default));
        Assert.Contains(preview.GetProperty("refusals").EnumerateArray(), r => r.GetString() == "technical-source-refused");
        await Assert.ThrowsAsync<RecoveryProblem>(() => Baselines(h).Confirm(h.Owner, new(p, preview.GetProperty("revision").GetString()!, "refused", true), default));
        Assert.Null(h.Store.Baseline(h.Owner, p.SeriesId));
    }
}
