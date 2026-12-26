using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Recovery;
using FlexGet.Api.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    private const string PerformanceOutput = "FLEXGET_HISTORICAL_PERF_OUT";

    /// <summary>
    /// Deterministic synthetic installation for the R4 measurement: 165 imported Python series
    /// (2475 releases) plus five registered native series with audited baselines (170
    /// registered), 75 configured series sharing one mounted media inventory, and N retained
    /// observations and N retained receipts. Runs only when explicitly requested, alone.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    public async Task HistoricalPerformance_SyntheticInstallationMeasurement(int retained)
    {
        if (Environment.GetEnvironmentVariable(PerformanceOutput) is not { Length: > 0 } output) return;
        var (h, _, fresh, ids) = await PerformanceInstallation(retained);
        await using var __ = h;
        var facts = h.Factory.Services.GetRequiredService<HistoricalFacts>();
        var results = new List<object>();
        var Measure = Measurer(retained, results);
        for (int repeat = 0; repeat < 2; repeat++)
        {
            Measure("applicability-all-baselines", () => string.Join(',', ids.Select(id => HistoricalBaselines.Applicability(h.Store, h.Outbox, h.Owner, id, default) ?? "applicable")));
            Measure("unified-history-all-baselines", () => string.Join(',', fresh.Select(n => string.Join('|', h.Unified(n).Refusals.Select(r => r.Code).Distinct()))));
            Measure("historical-facts-one", () => JsonSerializer.Serialize(facts.Read(h.Owner, ids[0], default)).Length);
            Measure("reference-descriptors-all", () =>
            {
                using var scope = HistoricalSnapshot.Open();
                return string.Join(',', h.Store.ListSeries(h.Owner, default).Select(s => HistoricalReferences.Describe(h.Store, h.Outbox, h.Owner, s.Id, default).Kind)
                    .GroupBy(k => k).OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count()));
            });
        }
        await File.AppendAllTextAsync(output, string.Join('\n', results.Select(r => JsonSerializer.Serialize(r))) + "\n");
    }

    /// <summary>One measurement: elapsed time, allocation and historical work of one operation.</summary>
    private static Action<string, Func<object?>> Measurer(int retained, List<object> results) => (operation, action) =>
    {
        GC.Collect(); GC.WaitForPendingFinalizers();
        var allocated = GC.GetTotalAllocatedBytes(true);
        using var scope = HistoricalWork.Measure(out var work);
        var timer = Stopwatch.StartNew();
        string outcome;
        try { outcome = action()?.ToString() ?? "null"; }
        catch (Exception e) { outcome = "exception:" + e.GetType().Name + ":" + e.Message; }
        timer.Stop();
        results.Add(new { retained, operation, elapsedMs = timer.Elapsed.TotalMilliseconds, outcome = outcome.Length > 160 ? outcome[..160] : outcome,
            allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated, workingSet = Environment.WorkingSet,
            peakWorkingSet = Process.GetCurrentProcess().PeakWorkingSet64, work = work.Snapshot() });
    };

    /// <summary>The synthetic R4 installation described above, with N retained observations and receipts.</summary>
    private static async Task<(Harness H, string[] Python, string[] Fresh, List<string> Ids)> PerformanceInstallation(int retained)
    {
        // 165 supported Python series plus one unsupported sequence series that is reconciled below.
        var python = Enumerable.Range(1, 165).Select(i => $"Py{i:D3}").Append("Seq001").ToArray();
        var fresh = Enumerable.Range(1, 5).Select(i => $"Fresh{i:D2}").ToArray();
        var configured = python.Take(70).Concat(fresh).Append("Seq001").ToArray();
        var h = await Harness.Start(series: python, import: false,
            yaml: "[" + string.Join(", ", configured.Select(n => $"{{{n}: {{identified_by: ep}}}}")) + "]",
            tasks: "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', exists_series: /synthetic-media, transmission: true}}");
        var releases = new StringBuilder();
        int episode = 0;
        for (int s = 1; s <= 165; s++)
            for (int e = 1; e <= 15; e++)
            {
                episode++;
                releases.Append($"INSERT INTO series_episodes VALUES({episode},'S01E{e:D2}',1,{e},'ep',{s});");
                releases.Append($"INSERT INTO episode_releases VALUES({episode},{episode},'720p hdtv h264',0,1,'{python[s - 1]}.S01E{e:D2}.720p.HDTV.x264-GRP','2020-01-01');");
            }
        releases.Append("UPDATE series SET identified_by='sequence',begin_episode_id=99999 WHERE id=166;INSERT INTO series_episodes VALUES(99999,'1',0,2,'sequence',166);");
        h.Sql(h.Fixture.DatabasePath, "BEGIN;" + releases + "COMMIT;");
        new FlexGet.Api.Import.LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        var media = Path.Combine(h.Fixture.DirectoryPath, "synthetic-media"); Directory.CreateDirectory(media);
        foreach (var name in configured.Take(70)) for (int e = 1; e <= 4; e++) File.WriteAllText(Path.Combine(media, $"{name}.S01E{e:D2}.720p.HDTV.x264.mkv"), "synthetic");
        h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_SERIES_MOUNTS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["/synthetic-media"] = media });
        GrantRegistration(h);
        var cutoff = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var ids = new List<string>();
        foreach (var name in fresh)
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, (await RegisterIdentity(h, name)).Status);
            var id = h.Store.ResolveSeries(h.Owner, name)!.Id; ids.Add(id);
            var proposal = new BaselineProposal(id, cutoff, HistoricalBaselines.Channels.Select(c => new CoverageChannel(c, "attested", "available",
                $"All known acquisition history of {name} strictly before the cutoff", cutoff, ["synthetic-reviewed-inventory"],
                "Synthetic operator reviewed the complete known channel inventory", HistoricalBaselines.KnowledgeStatement, true,
                "Retained technical records alone do not certify every historical channel", [], [])).ToArray(), [], "Synthetic measurement baseline");
            var preview = JsonSerializer.SerializeToElement(await Baselines(h).Preview(h.Owner, proposal, default));
            Assert.Empty(preview.GetProperty("refusals").EnumerateArray());
            await Baselines(h).Confirm(h.Owner, new(proposal, preview.GetProperty("revision").GetString()!, "perf-" + name, true), default);
        }
        // A reconciliation type besides the baselines: reviewed presence over an unsupported series.
        var sequence = h.Store.ResolveSeries(h.Owner, "Seq001")!.Id;
        await RegisterExternal(h, new ExternalEpisodeProposal(sequence, "S01E01", "operator-presence", "synthetic-external-library",
            "I attest this episode was present in the reviewed external library; original acquisition details are unknown", "Synthetic"), "perf-presence");
        var reconciliation = new ReconciliationProposal(sequence, [new(99999, "unresolved", null, "Synthetic review", ["synthetic"])], "Synthetic reconciliation");
        await Reconciler(h).Confirm(h.Owner, new(reconciliation, RJson(await Reconciler(h).Preview(h.Owner, reconciliation, default)).GetProperty("revision").GetString()!,
            "perf-reconciliation", true), default);
        // Retained activity of configured Python series: N observations in RSS-sized batches
        // of at most 100, and N retained receipts whose entries were filtered out.
        for (int batch = 0; batch * 100 < retained; batch++)
            h.Outbox.RecordDiscoveries(h.Owner, $"perf-observation-{batch:D4}", Enumerable.Range(0, Math.Min(100, retained - batch * 100)).Select(i =>
                new ReleaseObservation($"E{i}", new(python[(batch * 100 + i) % 70], null, $"S02E{i % 20 + 1:D2}", "720p hdtv h264", 0, Sha($"perf-{batch}-{i}")), null, null)).ToArray());
        var receipts = new StringBuilder("BEGIN;");
        for (int r = 0; r < retained; r++)
        {
            var body = JsonSerializer.Serialize(new ExecutionRecord($"perf-receipt-{r:D5}", "fixture_task", "source-fixture", "execute", "completed",
                DateTimeOffset.Parse("2026-02-01T00:00:00Z").AddMinutes(r), DateTimeOffset.Parse("2026-02-01T00:00:01Z").AddMinutes(r),
                [new("E1", $"{python[r % 70]}.S03E01.720p.HDTV.x264-GRP", "rejected", "filtered-out", "SeriesLowerCandidate")], Origin: "task"));
            receipts.Append($"INSERT INTO execution_safety_receipts VALUES('perf-receipt-{r:D5}','{h.Owner}','{body}','2026-02-01T00:00:00Z');");
        }
        h.Sql(h.Ledger, receipts.Append("COMMIT;").ToString());
        return (h, python, fresh, ids);
    }
}
