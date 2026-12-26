using System.Text.Json;
using FlexGet.Api.Import;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1C.1: the imported shared history is used only when its import completed and belongs to the
/// current source; older sources do not remove protection; retry state continues natively; the
/// native reading matches the legacy one; history unavailability leaves no lasting refusal.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string RetryTask = ", retry_task: {rss: 'https://fixture.invalid/r', seen: false, retry_failed: {retry_time: '1 hour', max_retries: 5}, series: [{Show: {identified_by: ep}}], transmission: true}";
    private const string SeenTask = ", seen_task: {rss: 'https://fixture.invalid/s', seen: true, retry_failed: false, series: [{Show: {identified_by: ep}}], transmission: true}";

    private static void SeenAt(Harness h, int record, string added, params (string Field, string Value)[] fields) =>
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO seen_entry VALUES({record},'movie_task','{added}',0);" +
            string.Concat(fields.Select((f, i) => $"INSERT INTO seen_field VALUES({record * 10 + i},{record},'{f.Field}','{f.Value}');")));

    private static string Revision(Harness h) => string.Join(";", h.Rows(h.State, "SELECT * FROM native_evidence_revision"));

    private static string[] Trace(JsonElement simulation) =>
        [.. simulation.GetProperty("entries")[0].GetProperty("trace").EnumerateArray().Select(t => t.GetString()!)];

    [Fact]
    public async Task S1C1_SharedHistoryPublishedByAnImportThatDidNotCompleteIsNeverUsed()
    {
        await using var h = await SharedHarness();
        SeenAt(h, 1, "2024-01-02 03:04:05", ("imdb_id", "tt1000002"));
        // Stopped after the shared history was published, before the run completed.
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath,
            observe: (stage, _) => { if (stage == LegacyImportStage.SharedHistoryPublished) throw new IOException("interrupted"); });
        Assert.NotEqual(LegacyImportOutcome.Completed, report.Outcome);
        var shared = h.Store.SharedHistory(h.Owner)!;
        Assert.Equal((true, false), (shared.Complete, shared.RunCompleted));
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        Assert.NotEqual("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));
        Assert.Contains("native-movie-history-incomplete", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1C1_SharedHistoryOfAnotherRunOrSourceIsNotApplicable()
    {
        await using var h = await SharedHarness();
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        var run = h.Store.SharedHistory(h.Owner)!.RunId;
        Assert.True(h.Store.SharedHistory(h.Owner)!.Usable);
        // Its run did not complete after all.
        h.Sql(h.State, $"UPDATE native_import_runs SET status='failed' WHERE id='{run}'");
        Assert.Contains("native-movie-history-incomplete", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        h.Sql(h.State, $"UPDATE native_import_runs SET status='completed' WHERE id='{run}'");
        // Its evidence is not of the bytes its run read.
        h.Sql(h.State, "UPDATE native_shared_history SET source_fingerprint='sha256:another'");
        Assert.Contains("native-movie-history-not-applicable", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        // Its run predates the current source generation.
        h.Sql(h.State, "UPDATE native_shared_history SET source_fingerprint=(SELECT source_fingerprint FROM native_import_runs WHERE id=native_shared_history.run_id)");
        Assert.True(h.Store.SharedHistory(h.Owner)!.Usable);
        h.Sql(h.State, $"CREATE TEMP TABLE newer AS SELECT * FROM native_import_runs WHERE id='{run}'; UPDATE newer SET id='Rnewer';" +
            "INSERT INTO native_import_runs SELECT * FROM newer; UPDATE native_source_generation SET first_run='Rnewer'");
        Assert.Contains("native-movie-history-not-applicable", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1C1_AnOlderLibraryDoesNotRemoveImportedProtectionAndTheCurrentOneRestoresIt()
    {
        await using var h = await SharedHarness();
        SeenAt(h, 1, "2024-01-02 03:04:05", ("imdb_id", "tt1000001"));
        h.Import();
        var older = h.Fixture.DatabasePath + ".older";
        File.Copy(h.Fixture.DatabasePath, older);
        SeenAt(h, 2, "2024-05-01 00:00:00", ("imdb_id", "tt1000002"));
        h.Import();
        var current = h.Fixture.DatabasePath + ".current";
        File.Copy(h.Fixture.DatabasePath, current);
        Assert.True(h.Store.SharedHistory(h.Owner)!.Usable);

        // The older library is refused as a regression: nothing it lacks is removed, nothing executes.
        File.Copy(older, h.Fixture.DatabasePath, overwrite: true);
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        Assert.Contains(h.Store.ImportConflicts(h.Owner, report.RunId), c => c.Kind == SourceContinuity.SharedHistoryRegressed);
        Assert.False(h.Store.SharedHistory(h.Owner)!.Usable);
        Assert.Equal(2, h.Rows(h.State, "SELECT COUNT(*) FROM native_shared_seen").Select(int.Parse).Single());
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        Assert.NotEqual("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));

        // The current library again: usable, and the newer record still protects.
        File.Copy(current, h.Fixture.DatabasePath);
        h.Import();
        File.Delete(h.Fixture.DatabasePath);
        Assert.True(h.Store.SharedHistory(h.Owner)!.Usable);
        Assert.Equal("rejected", Decided(await SimulateTask(h, "movie_task", Wanted))[0]);
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1C1_LegitimateRetryChangesAreImported()
    {
        await using var h = await SharedHarness(RetryTask);
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var later = DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-ddTHH:mm:ssZ");
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Second}','{Magnet(Second)}',1,'{future}');" +
            $"INSERT INTO failed VALUES(2,'{Third}','{Magnet(Third)}',1,'{future}');");
        h.Import();
        // Second's retry succeeded in Python (its row left), Third failed again (its count grew).
        h.Sql(h.Fixture.DatabasePath, $"DELETE FROM failed WHERE id=1; UPDATE failed SET count=2, retry_time='{later}' WHERE id=2");
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
        Assert.Empty(h.Store.ImportConflicts(h.Owner, report.RunId));
        Assert.True(h.Store.SharedHistory(h.Owner)!.Usable);
        await WithoutPython(h);
        Assert.Equal(["accepted", "rejected"], Decided(await SimulateTask(h, "retry_task", Second, Third)));
    }

    [Fact]
    public async Task S1C1_ACorrectedTimeZoneReinterpretsRetriesAndAnUnchangedReimportChangesNothing()
    {
        await using var h = await SharedHarness(RetryTask);
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Third}','{Magnet(Third)}',1,'2020-01-01 00:00:00')");
        h.Import();
        Assert.Equal("retry-timezone-unverified", h.Rows(h.State, "SELECT refusal FROM native_shared_failure")[0]);
        h.Settings["FLEXGET_LEGACY_TIME_ZONE"] = "UTC";
        await h.Restart();
        h.Import();
        Assert.Equal("2020-01-01T00:00:00.0000000+00:00|", h.Rows(h.State, "SELECT retry_at,refusal FROM native_shared_failure")[0]);
        // Unchanged bytes read the same way: the shared publish rewrites nothing and changes no evidence.
        var rows = Shared(h);
        var at = new Dictionary<LegacyImportStage, string>();
        new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath, observe: (stage, _) =>
        { if (stage is LegacyImportStage.Verifying or LegacyImportStage.SharedHistoryPublished) at[stage] = Revision(h); });
        Assert.Equal(at[LegacyImportStage.Verifying], at[LegacyImportStage.SharedHistoryPublished]);
        Assert.Equal(rows, Shared(h));
        await WithoutPython(h);
        Assert.Equal("accepted", Decided(await SimulateTask(h, "retry_task", Third))[0]);
    }

    [Fact]
    public async Task S1C1_ANativeFailureAfterAnImportedOneContinuesItsCountAcrossRestartAndReimport()
    {
        await using var h = await SharedHarness(RetryTask);
        var past = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Second}','{Magnet(Second)}',2,'{past}');" +
            $"INSERT INTO failed VALUES(2,'{Third}','{Magnet(Third)}',1,'{past}');");
        h.Import();
        var backup = h.Fixture.DatabasePath + ".retry";
        File.Copy(h.Fixture.DatabasePath, backup);
        await WithoutPython(h);
        // The imported retry is due; the attempt fails.
        Assert.Equal("failed", Status(await RunTask(h, "retry_task", [Second], mode: "add-refused"), Second));
        var failure = Assert.Single(h.Store.Read(h.Owner).Failures);
        Assert.Equal(3, failure.Count);
        Assert.True(failure.RetryAt > DateTimeOffset.UtcNow);
        // The updated state is the one used, after a restart and after the same library is imported again.
        Assert.Equal("rejected", Decided(await SimulateTask(h, "retry_task", Second))[0]);
        await h.Restart();
        Assert.Equal("rejected", Decided(await SimulateTask(h, "retry_task", Second))[0]);
        File.Copy(backup, h.Fixture.DatabasePath);
        h.Import();
        File.Delete(h.Fixture.DatabasePath);
        Assert.Equal(3, Assert.Single(h.Store.Read(h.Owner).Failures).Count);
        Assert.Equal("rejected", Decided(await SimulateTask(h, "retry_task", Second))[0]);
        // A due retry that succeeds is not retried again.
        Assert.Equal("submitted", Status(await RunTask(h, "retry_task", [Third]), Third));
        Assert.NotEqual("submitted", Status(await RunTask(h, "retry_task", [Third]), Third));
        // The refused attempt and the successful one: nothing else was sent.
        Assert.Equal(2, Adds(h));
    }

    /// <summary>Non-text values, an unknown zone and the shared row bound decide as the Python library does.</summary>
    [Fact]
    public async Task S1C1_MalformedAndBoundaryRecordsDecideAsThePythonLibraryDoes()
    {
        await using var h = await SharedHarness(RetryTask + SeenTask, settings: new() { ["FLEXGET_LEGACY_TIME_ZONE"] = "Not/AZone" });
        // A value column without text affinity keeps an integer, which no text value equals.
        h.Sql(h.Fixture.DatabasePath, "DROP TABLE seen_field; CREATE TABLE seen_field(id INTEGER PRIMARY KEY, seen_entry_id INTEGER, field TEXT, value);" +
            "INSERT INTO seen_entry VALUES(1,'movie_task','2024-01-02 03:04:05',0); INSERT INTO seen_field VALUES(10,1,'tmdb_id',103);" +
            // Many records of one title: beyond the bound on the rows one evaluation reads.
            string.Concat(Enumerable.Range(2, 4100).Select(i => $"INSERT INTO seen_entry VALUES({i},'other','2024-01-02 03:04:05',0); INSERT INTO seen_field VALUES({i * 10},{i},'title','{Fifth}');")) +
            // A retry stored as UTC, and one stored as local time in a zone that does not exist.
            $"INSERT INTO failed VALUES(1,'{Second}','{Magnet(Second)}',1,'{DateTimeOffset.UtcNow.AddDays(1):yyyy-MM-ddTHH:mm:ssZ}');" +
            $"INSERT INTO failed VALUES(2,'{Third}','{Magnet(Third)}',1,'2020-01-01 00:00:00');");
        h.Import();
        Movie(h, Other, "tt1000003", "103");
        var cases = new (string Task, string Title)[] { ("movie_task", Other), ("retry_task", Second), ("retry_task", Third), ("seen_task", Fifth), ("seen_task", Fourth) };
        var legacy = new List<string>();
        foreach (var (task, title) in cases)
        {
            var simulated = (await SimulateTask(h, task, title)).GetProperty("entries")[0];
            legacy.Add(simulated.GetProperty("decision").GetString()!);
        }
        await WithoutPython(h);
        for (int i = 0; i < cases.Length; i++)
            Assert.Equal((cases[i].Title, legacy[i]), (cases[i].Title, (await SimulateTask(h, cases[i].Task, cases[i].Title)).GetProperty("entries")[0].GetProperty("decision").GetString()!));
        Assert.Equal(["accepted", "rejected", "undecided", "undecided", "accepted"], legacy);
    }

    [Fact]
    public async Task S1C1_AnExecutionWithheldForMissingHistoryLeavesNoLastingRefusal()
    {
        await using var h = await SharedHarness(SeenTask);
        var backup = h.Fixture.DatabasePath + ".seen";
        File.Copy(h.Fixture.DatabasePath, backup);
        // 1. The required history is incomplete: a series-only import.
        h.Sql(h.State, "DELETE FROM native_shared_history");
        await WithoutPython(h);
        // 2. Executed and withheld.
        Assert.Equal("blocked", Status(await RunTask(h, "seen_task", [Second]), Second));
        Assert.Contains("native-seen-history-not-imported", Issues(await SimulateTask(h, "seen_task", Second), Second));
        // 3. The history is imported.
        File.Copy(backup, h.Fixture.DatabasePath);
        h.Import();
        File.Delete(h.Fixture.DatabasePath);
        // 4 and 5. Executed again: submitted exactly once.
        Assert.Equal("submitted", Status(await RunTask(h, "seen_task", [Second]), Second));
        Assert.NotEqual("submitted", Status(await RunTask(h, "seen_task", [Second]), Second));
        Assert.Equal(1, Adds(h));
        Assert.DoesNotContain("discovery-boundary-unverified", h.Refusals());
    }

    [Fact]
    public async Task S1C1_ANativeMovieOfCompleteSharedHistorySaysItsHistoryIsTheNativeStore()
    {
        await using var h = await SharedHarness();
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        var trace = Trace(await SimulateTask(h, "movie_task", Wanted));
        Assert.Contains("history:native-store", trace);
        Assert.DoesNotContain("history:incomplete", trace);
        h.Sql(h.State, "DELETE FROM native_shared_history");
        Assert.Contains("history:incomplete", Trace(await SimulateTask(h, "movie_task", Wanted)));
    }
}
