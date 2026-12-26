using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Authority;
using FlexGet.Api.Configuration;
using FlexGet.Api.Import;
using FlexGet.Api.Operations;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S9.1 Stages 5-7 second independent review corrections IR1-IR4 (synthetic fixtures only).</summary>
public sealed partial class NativeReleaseEventTests
{
    // ---------------- IR1: change registration race ----------------

    // ---------------- IR4: durable reconciliation invalidation ----------------

    private static Dictionary<string, string> Uploads(Harness? _ = null) => new()
    {
        ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
        ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(Path.GetTempPath(), "flexget-ir4-" + Guid.NewGuid().ToString("N")[..12])
    };

    private static async Task<(Harness H, string Series)> ReconciledWith(Dictionary<string, string>? settings)
    {
        var h = await RegistrationHarness(settings: settings); SeedRegistrationActivity(h, classifyHistoricalManual: true);
        var series = Incomplete(h);
        await RegisterExternal(h, new ExternalEpisodeProposal(series, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "ir4-presence");
        var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(p, RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!, "ir4", true), default);
        Assert.Equal("applicable", Applicability(h, series));
        return (h, series);
    }

    private static async Task SaveConfiguration(Harness h, string yaml)
    {
        using var content = new StringContent(yaml, Encoding.UTF8, "text/plain");
        using var response = await h.Client.PutAsync("/api/management/configuration", content);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task IR4_SourceActivationFollowedByRestorationLeavesTheReconciliationOutdated()
    {
        var (h, series) = await ReconciledWith(Uploads()); await using var _ = h;
        var yaml = File.ReadAllText(h.Fixture.YamlPath);
        await SaveConfiguration(h, yaml.Replace("seen: false", "seen: true"));
        Assert.Equal("outdated:historical-reference-changed:reconciliation-review-required", Applicability(h, series));
        await SaveConfiguration(h, yaml);
        Assert.StartsWith("outdated:historical-reference-changed", Applicability(h, series));
        await h.Restart();
        Assert.StartsWith("outdated:historical-reference-changed", Applicability(h, series));
        Assert.Single(h.Store.Reconciliations(h.Owner, series));
    }

    [Fact]
    public async Task IR4_ARecoveryDecisionMakesTheReconciliationOutdatedDurably()
    {
        var (h, series) = await ReconciledWith(null); await using var _ = h;
        Grant(h);
        var conflict = (await Conflicts(h)).First(c => c.GetProperty("options").GetRawText().Contains("\"reviewed\"", StringComparison.Ordinal));
        var (status, body) = await Send(h, Request(conflict, "reviewed"));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("outdated:historical-reference-changed:reconciliation-review-required", Applicability(h, series));
        // The decision is final and recorded; equivalent evidence afterwards revives nothing.
        await h.Restart();
        Assert.StartsWith("outdated:historical-reference-changed", Applicability(h, series));
    }

    [Theory]
    [InlineData("importer-fails")]
    [InlineData("fence-fails")]
    public async Task IR4_FailedAndInterruptedImportsKeepTheReconciliationConservative(string failure)
    {
        var (h, series) = await ReconciledWith(null); await using var _ = h;
        var imports = h.Factory.Services.GetRequiredService<SeriesImportService>();
        if (failure == "importer-fails") imports.Observe = (_, _, _) => throw new InvalidDataException("fixture interruption");
        else h.Sql(h.State, "CREATE TRIGGER fixture_fence_failure BEFORE INSERT ON native_reference_revision BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        var runs = h.Rows(h.State, "SELECT * FROM native_import_runs ORDER BY rowid");
        var result = await Task.Run(() => imports.Import(h.Owner, default));
        imports.Observe = null;
        Assert.NotEqual(SeriesImportState.Completed, result.Import.State);
        if (failure == "importer-fails")
            // The review requirement was recorded before the import began, whatever became of it.
            Assert.Equal("outdated:historical-reference-changed:reconciliation-review-required", Applicability(h, series));
        else
        {
            // The requirement could not be recorded, so the import did not start; nothing changed.
            Assert.Equal(runs, h.Rows(h.State, "SELECT * FROM native_import_runs ORDER BY rowid"));
            h.Sql(h.State, "DROP TRIGGER fixture_fence_failure");
            Assert.Equal("applicable", Applicability(h, series));
        }
    }

    [Theory]
    [InlineData("activation-first")]
    [InlineData("confirmation-first")]
    public async Task IR4_AReconciliationConfirmationAndASourceActivationNeverInterleave(string order)
    {
        await using var h = await RegistrationHarness(settings: Uploads()); SeedRegistrationActivity(h, classifyHistoricalManual: true);
        var series = Incomplete(h);
        await RegisterExternal(h, new ExternalEpisodeProposal(series, "S01E07", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "ir4-presence");
        var p = new ReconciliationProposal(series, [Map(900, "unresolved")], "Synthetic reconciliation");
        var revision = RJson(await Reconciler(h).Preview(h.Owner, p, default)).GetProperty("revision").GetString()!;
        var sources = h.Factory.Services.GetRequiredService<ImportedSources>();
        var original = sources.BeforeActivation!;
        using var reached = new SemaphoreSlim(0); using var release = new SemaphoreSlim(0);
        var yaml = File.ReadAllText(h.Fixture.YamlPath).Replace("seen: false", "seen: true");
        if (order == "activation-first")
        {
            // The activation holds the sources write lock at its fence when the confirmation arrives.
            sources.BeforeActivation = () => { original(); reached.Release(); release.Wait(TimeSpan.FromSeconds(60)); };
            var saving = SaveConfiguration(h, yaml);
            Assert.True(await reached.WaitAsync(TimeSpan.FromSeconds(60)));
            var confirming = Reconciler(h).Confirm(h.Owner, new(p, revision, "ir4-concurrent", true), default);
            Assert.NotSame(confirming, await Task.WhenAny(confirming, Task.Delay(500)));
            release.Release();
            await saving;
            await confirming;
            // Serialized behind the activation, the confirmation assessed the evidence after it: the
            // source content it binds is the activated one, and its own revision follows the
            // activation's review requirement, so it is the applicable interpretation.
            Assert.Single(h.Store.Reconciliations(h.Owner, series));
            Assert.Equal("applicable", Applicability(h, series));
        }
        else
        {
            await Reconciler(h).Confirm(h.Owner, new(p, revision, "ir4-concurrent", true), default);
            Assert.Equal("applicable", Applicability(h, series));
            await SaveConfiguration(h, yaml);
            Assert.Equal("outdated:historical-reference-changed:reconciliation-review-required", Applicability(h, series));
        }
        sources.BeforeActivation = original;
    }
}
