using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using FlexGet.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1C: the seen, movie and retry history imported with the Python library, and native movie
/// execution through the mocked daemon without the Python library (synthetic fixtures only).
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string MovieTask = "movie_task: {rss: 'https://fixture.invalid/movies', seen: false, retry_failed: false, seen_movies: strict, transmission: true, " +
        "crossmatch: {from: [{imdb_watchlist: {user_id: ur1234567, list: watchlist, type: movies}}], fields: [imdb_id], action: accept}}";
    private const string SeriesTasks = "fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}";
    private const string Downloaded = "Old.Movie.2019.720p.WEB-DL.x264-AAA", Wanted = "New.Movie.2021.1080p.BluRay.x264-AAA",
        WantedAgain = "New.Movie.2021.720p.WEB-DL.x264-BBB", Other = "Third.Movie.2022.1080p.BluRay.x264-AAA";

    private sealed class MovieWatchlist : IImdbWatchlistSource
    {
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
            new(new HashSet<string> { "tt1000001", "tt1000002", "tt1000003" });
    }

    private static Task<Harness> SharedHarness(string tasks = "", bool import = true, Dictionary<string, string>? settings = null) =>
        Harness.Start(tasks: "tasks: {" + SeriesTasks + ", " + MovieTask + tasks + "}", import: import, settings: settings, releases: [(A, true)],
            services: s => { s.RemoveAll<IImdbWatchlistSource>(); s.AddSingleton<IImdbWatchlistSource>(new MovieWatchlist()); });

    private static void Movie(Harness h, string title, string imdb, string? tmdb = null) =>
        h.Feed.Extra[title] = $"<imdb_id>{imdb}</imdb_id>" + (tmdb is null ? "" : $"<tmdb_id>{tmdb}</tmdb_id>");

    /// <summary>One Python seen record of a task, with its fields.</summary>
    private static void Seen(Harness h, int record, string feed, int? local, params (string Field, string Value)[] fields) =>
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO seen_entry VALUES({record},'{feed}','2024-01-02 03:04:05',{(local is null ? "NULL" : local)});" +
            string.Concat(fields.Select((f, i) => $"INSERT INTO seen_field VALUES({record * 10 + i},{record},'{f.Field}','{f.Value}');")));

    private static async Task<JsonElement> SimulateTask(Harness h, string task, params string[] titles)
    {
        using var response = await h.Client.PostAsJsonAsync("/api/simulation/run", new
        {
            task,
            showTitles = true,
            rssXml = "<rss version='2.0'><channel><title>F</title>" + string.Concat(titles.Select(t =>
                $"<item><title>{t}</title><link>{Magnet(t)}</link>{h.Feed.Extra.GetValueOrDefault(t)}</item>")) + "</channel></rss>"
        });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>What each entry was decided, and why, in feed order.</summary>
    private static string[] Decisions(JsonElement simulation) => [.. simulation.GetProperty("entries").EnumerateArray()
        .Select(e => e.GetProperty("title").GetString() + "=" + e.GetProperty("decision").GetString() + ":" + e.GetProperty("reason").GetString())];

    private static string[] Shared(Harness h) =>
        [.. h.Rows(h.State, "SELECT owner,field_id,record,feed,local,added,field,value_hash,refusal FROM native_shared_seen ORDER BY field_id"),
         .. h.Rows(h.State, "SELECT owner,failure_id,title,url_hash,count,retry_at,refusal FROM native_shared_failure ORDER BY failure_id"),
         .. h.Rows(h.State, "SELECT state,seen_state,failure_state,seen_rows,failure_rows,refused_rows,source_fingerprint FROM native_shared_history")];

    [Fact]
    public async Task S1C_AnImportedInstallationExecutesMoviesNativelyAndKeepsItsDownloadedMoviesRejected()
    {
        await using var h = await SharedHarness();
        Seen(h, 1, "movie_task", 0, ("title", "Old.Movie.2019.1080p"), ("imdb_id", "tt1000001"), ("tmdb_id", "101"));
        h.Import();
        await WithoutPython(h);
        Movie(h, Downloaded, "tt1000001"); Movie(h, Wanted, "tt1000002"); Movie(h, WantedAgain, "tt1000002");

        var record = await RunTask(h, "movie_task", [Downloaded, Wanted, WantedAgain]);
        Assert.NotEqual("submitted", Status(record, Downloaded));
        // Alternate releases of one movie: one acquisition.
        Assert.Single(new[] { Wanted, WantedAgain }, title => Status(record, title) == "submitted");
        Assert.Equal(1, Adds(h));
        var again = await RunTask(h, "movie_task", [Downloaded, WantedAgain, Wanted]);
        Assert.DoesNotContain(again.GetProperty("entries").EnumerateArray(), e => e.GetProperty("status").GetString() == "submitted");
        Assert.Equal(1, Adds(h));
        var plan = (await SimulateTask(h, "movie_task", Downloaded)).GetProperty("entries")[0];
        Assert.Equal("rejected", plan.GetProperty("decision").GetString());
        Assert.Equal(("state-PreviouslySeen", "previously-seen"), (plan.GetProperty("reason").GetString(), plan.GetProperty("movie").GetProperty("history").GetString()));
    }

    [Fact]
    public async Task S1C_AFreshInstallationExecutesMoviesNatively()
    {
        await using var h = await SharedHarness(import: false);
        await WithoutPython(h);
        Assert.Null(h.Store.SharedHistory(h.Owner));
        Movie(h, Wanted, "tt1000002");
        Assert.Equal("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));
        Assert.NotEqual("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));
        Assert.Equal(1, Adds(h));
    }

    [Fact]
    public async Task S1C_AScheduledNativeMovieExecutionSubmitsThroughTheMockedDaemon()
    {
        await using var h = await SharedHarness();
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002"); Movie(h, Other, "tt1000003");
        foreach (var hosted in h.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<HostedScheduler>())
            await hosted.StopAsync(default);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.YamlPath)));
        var due = DateTimeOffset.UtcNow.AddSeconds(-10);
        h.History.CreateSchedule(new("movies", "movie_task", h.Owner, true, 1, new IntervalTrigger(3600, due)), fingerprint);
        ScheduleGrantFixture.Authorize(h.History, h.Owner, "movies");
        var before = due.AddMinutes(-1).UtcTicks;
        h.Sql(h.Ledger, $"UPDATE schedule_definitions SET created_ticks={before}; UPDATE schedule_revisions SET modified_ticks={before}; UPDATE schedule_grants SET created_ticks={before}");
        h.Feed.Titles = [Wanted, Other];
        var claim = h.History.ClaimOccurrence(h.Owner, "movies", 1, due, fingerprint);
        var occurrence = await h.Factory.Services.GetRequiredService<ITaskExecutionCoordinator>().ExecuteScheduled(new(h.Owner), claim, default);

        Assert.True(occurrence.State == ScheduleOccurrenceState.Finished, occurrence.State + " " + occurrence.Reason);
        Assert.Equal(2, Adds(h));
    }

    /// <summary>The native decisions are the decisions the Python library gave, record for record.</summary>
    [Fact]
    public async Task S1C_ImportedSeenScopesMovieIdentifiersAndRetriesDecideAsThePythonLibraryDid()
    {
        await using var h = await SharedHarness(", global_task: {rss: 'https://fixture.invalid/g', seen: true, retry_failed: false, series: [{Show: {identified_by: ep}}], transmission: true}" +
            ", local_task: {rss: 'https://fixture.invalid/l', seen: local, retry_failed: false, series: [{Show: {identified_by: ep}}], transmission: true}" +
            ", retry_task: {rss: 'https://fixture.invalid/r', seen: false, retry_failed: {retry_time: '1 hour', max_retries: 3}, series: [{Show: {identified_by: ep}}], transmission: true}");
        // Seen: global in another task, local in another task, local in this one, and no scope.
        Seen(h, 1, "other_task", 0, ("title", Second));
        Seen(h, 2, "other_task", 1, ("title", Third));
        Seen(h, 3, "local_task", 1, ("title", Fourth));
        Seen(h, 4, "other_task", null, ("title", Fifth));
        // Movies: one record with two identifiers, matched by either; a title is not a movie identifier.
        Seen(h, 5, "movie_task", 0, ("imdb_id", "tt1000001"), ("tmdb_id", "101"));
        Seen(h, 6, "movie_task", 0, ("title", Other));
        Movie(h, Downloaded, "tt1000009", "101"); Movie(h, Wanted, "tt1000001"); Movie(h, Other, "tt1000003");
        // Retries: waiting, due again, and over the retry limit.
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var past = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Second}','{Magnet(Second)}',1,'{future}');" +
            $"INSERT INTO failed VALUES(2,'{Third}','{Magnet(Third)}',1,'{past}');" +
            $"INSERT INTO failed VALUES(3,'{Fourth}','{Magnet(Fourth)}',4,'{past}');");
        h.Import();
        var cases = new (string Task, string[] Titles)[]
        {
            ("global_task", [Second, Third, Fourth, Fifth]), ("local_task", [Second, Third, Fourth, Fifth]),
            ("movie_task", [Downloaded, Wanted, Other]), ("retry_task", [Second, Third, Fourth, Fifth])
        };
        var legacy = new List<string[]>();
        foreach (var (task, titles) in cases) legacy.Add(Decisions(await SimulateTask(h, task, titles)));
        await WithoutPython(h);
        for (int i = 0; i < cases.Length; i++)
            Assert.Equal(legacy[i], Decisions(await SimulateTask(h, cases[i].Task, cases[i].Titles)));
        // What those decisions are.
        Assert.Equal(["rejected", "accepted", "accepted", "rejected"], Decided(await SimulateTask(h, "global_task", Second, Third, Fourth, Fifth)));
        Assert.Equal(["accepted", "accepted", "rejected", "accepted"], Decided(await SimulateTask(h, "local_task", Second, Third, Fourth, Fifth)));
        var movies = Decided(await SimulateTask(h, "movie_task", Downloaded, Wanted, Other));
        Assert.Equal(("rejected", "accepted"), (movies[0], movies[2]));
        var retries = Decided(await SimulateTask(h, "retry_task", Second, Third, Fourth, Fifth));
        Assert.Equal(("rejected", "accepted", "rejected", "accepted"), (retries[0], retries[1], retries[2], retries[3]));
        // Executed the same way.
        var executed = await RunTask(h, "retry_task", [Second, Third]);
        Assert.Equal(("submitted", false), (Status(executed, Third), Status(executed, Second) == "submitted"));
    }

    private static string[] Decided(JsonElement simulation) =>
        [.. simulation.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("decision").GetString()!)];

    [Fact]
    public async Task S1C_AnUnchangedReimportIsIdempotentAndNativeAcquisitionsSurviveIt()
    {
        await using var h = await SharedHarness();
        Seen(h, 1, "movie_task", 0, ("imdb_id", "tt1000001"));
        h.Sql(h.Fixture.DatabasePath, $"INSERT INTO failed VALUES(1,'{Third}','https://tracker.invalid/t?passkey=SECRET',2,'2030-01-01T00:00:00Z')");
        h.Import();
        var first = Shared(h);
        h.Import();
        Assert.Equal(first, Shared(h));
        // No address is stored.
        Assert.DoesNotContain(first, row => row.Contains("passkey") || row.Contains("tracker.invalid"));

        var backup = h.Fixture.DatabasePath + ".s1c";
        File.Copy(h.Fixture.DatabasePath, backup);
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        Assert.Equal("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        var remembered = h.Store.Read(h.Owner).Seen.Length;
        var events = h.Stored();
        // The library again, imported again: what this installation did stays.
        File.Copy(backup, h.Fixture.DatabasePath);
        h.Import();
        File.Delete(h.Fixture.DatabasePath);
        Assert.Equal(first, Shared(h));
        Assert.Equal(remembered, h.Store.Read(h.Owner).Seen.Length);
        Assert.Equal(events, h.Stored());
        Assert.NotEqual("submitted", Status(await RunTask(h, "movie_task", [Wanted, WantedAgain]), Wanted));
        Assert.NotEqual("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        Assert.Equal(2, Adds(h));
    }

    [Fact]
    public async Task S1C_IncompleteOrUnsupportedSharedHistoryWithholdsOnlyTheRulesThatNeedIt()
    {
        await using var h = await SharedHarness(", retry_task: {rss: 'https://fixture.invalid/r', seen: false, retry_failed: true, series: [{Show: {identified_by: ep}}], transmission: true}");
        // Another layout of the seen table, and a retry time stored as local time with no zone configured.
        h.Sql(h.Fixture.DatabasePath, "DROP TABLE seen_field; CREATE TABLE seen_field(id INTEGER PRIMARY KEY, seen_entry_id INTEGER, field TEXT);" +
            $"INSERT INTO failed VALUES(1,'{Third}','{Magnet(Third)}',1,'2020-01-01 00:00:00')");
        h.Import();
        Assert.Equal(("unsupported", "imported"), (h.Store.SharedHistory(h.Owner)!.SeenState, h.Store.SharedHistory(h.Owner)!.FailureState));
        // The Python library itself: a matched retry time it cannot place withholds the whole task.
        Assert.Contains("legacy-retry-timezone-unverified", Issues(await SimulateTask(h, "retry_task", Third, Fourth), Fourth));
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        var movie = await RunTask(h, "movie_task", [Wanted]);
        Assert.NotEqual("submitted", Status(movie, Wanted));
        Assert.Contains("native-movie-history-unsupported", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        // A task that needs no shared history still executes.
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        // Without that row matched, the retry history is read and the task executes.
        Assert.Equal("submitted", Status(await RunTask(h, "retry_task", [Fourth]), Fourth));
        // Natively as in Python: the unconverted row is never read as due, nor is the task read without it.
        Assert.Contains("native-retry-history-unsupported", Issues(await SimulateTask(h, "retry_task", Third, Fifth), Fifth));
        var retry = await RunTask(h, "retry_task", [Third, Fifth]);
        Assert.NotEqual("submitted", Status(retry, Third));
        Assert.NotEqual("submitted", Status(retry, Fifth));
        Assert.Equal(2, Adds(h));
    }

    [Fact]
    public async Task S1C_AnInterruptedImportOrASeriesOnlyImportNeverReadsAsCompleteSharedHistory()
    {
        await using var h = await SharedHarness();
        Assert.True(h.Store.SharedHistory(h.Owner)!.Complete);
        // Interrupted after the series were written, before the shared history was published.
        var report = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath,
            observe: (stage, _) => { if (stage == LegacyImportStage.Verifying) throw new IOException("interrupted"); });
        Assert.NotEqual(LegacyImportOutcome.Completed, report.Outcome);
        Assert.False(h.Store.SharedHistory(h.Owner)!.Complete);
        await WithoutPython(h);
        Movie(h, Wanted, "tt1000002");
        Assert.NotEqual("submitted", Status(await RunTask(h, "movie_task", [Wanted]), Wanted));
        Assert.Contains("native-movie-history-incomplete", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        // An import that recorded series only (before S1C) is not shared history either.
        h.Sql(h.State, "DELETE FROM native_shared_history");
        Assert.Contains("native-movie-history-not-imported", Issues(await SimulateTask(h, "movie_task", Wanted), Wanted));
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1C_DeletingAManualMovieReceiptKeepsItsClassificationAndBlocksNoSeries()
    {
        await using var h = await SharedHarness();
        await WithoutPython(h);
        var movie = await Manual(h, "Fixture.Movie.2020.1080p.BluRay.x264", "Movie");
        Assert.Equal("submitted", movie.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal("movie", Assert.Single(h.History.SubmissionIntents(h.Owner)).Classification);
        using (var deleted = await h.Client.DeleteAsync("/api/execution/history/" + movie.GetProperty("id").GetString()))
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        await h.Restart();
        Assert.Equal("movie", Assert.Single(h.History.SubmissionIntents(h.Owner)).Classification);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
        Assert.Equal(2, Adds(h));
    }
}
