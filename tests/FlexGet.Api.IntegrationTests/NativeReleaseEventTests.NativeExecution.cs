using System.Net;
using FlexGet.Api.Execution;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// S1 native execution independence (synthetic fixtures only): a task is planned, confirmed and
/// submitted to the mocked Transmission daemon with no Python library configured, from the native
/// store alone; missing or incomplete native history withholds the affected series.
/// </summary>
public sealed partial class NativeReleaseEventTests
{
    private const string Episode2Better = "Show.S01E02.1080p.HDTV.x264-AAA";

    /// <summary>
    /// No Python library (the setting is empty and the file itself is gone), with native authority
    /// recorded directly in the ledger. The S1D tests reach it through the transition instead.
    /// </summary>
    private static async Task WithoutPython(Harness h)
    {
        h.Settings["FLEXGET_LEGACY_DB"] = "";
        File.Delete(h.Fixture.DatabasePath);
        if (h.History.InstallationAuthority()?.Authority != ExecutionHistoryStore.NativeAuthority)
            h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", h.Owner, h.History.IntentWatermark());
        await h.Restart();
    }

    private static JsonElement Entry(JsonElement record, string title) =>
        record.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("title").GetString() == title);


    private static async Task<JsonElement> Simulate(Harness h, params string[] titles)
    {
        using var response = await h.Client.PostAsJsonAsync("/api/simulation/run", new
        {
            task = "fixture_task",
            showTitles = true,
            rssXml = "<rss version='2.0'><channel><title>F</title>" + string.Concat(titles.Select((t, i) =>
                $"<item><title>{t}</title><link>https://fixture.invalid/{i}</link></item>")) + "</channel></rss>"
        });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string?[] Issues(JsonElement simulation, string title) => [.. simulation.GetProperty("entries").EnumerateArray()
        .Single(e => e.GetProperty("title").GetString() == title).GetProperty("unsupportedRules").EnumerateArray().Select(i => i.GetString())];

    [Fact]
    public async Task S1_ASeriesTaskExecutesFromNativeHistoryWithoutThePythonLibrary()
    {
        await using var h = await Harness.Start(releases: [(A, true)]);
        await WithoutPython(h);
        Assert.False(File.Exists(h.Fixture.DatabasePath));
        // S01E01 was downloaded (imported history): a better quality is not taken again.
        var first = await RunTask(h, "fixture_task", [HigherQuality, Second]);
        Assert.Equal("filtered-out", Entry(first, HigherQuality).GetProperty("status").GetString());
        Assert.True(Entry(first, Second).GetProperty("status").GetString() == "submitted", Entry(first, Second).GetRawText());
        Assert.Equal(1, Adds(h));
        // The episode now handed off is not submitted again, in any release.
        var second = await RunTask(h, "fixture_task", [Second, Episode2Better]);
        Assert.Equal(1, Adds(h));
        Assert.DoesNotContain(second.GetProperty("entries").EnumerateArray(), e => e.GetProperty("status").GetString() is "submitted" or "eligible");
    }

    [Fact]
    public async Task S1_ASeriesWithoutNativeIdentityOrEstablishedHistoryIsWithheldAndTheOthersExecute()
    {
        await using var h = await Harness.Start(yaml: "[{Show: {identified_by: ep}}, {Other: {identified_by: ep}}, {Fresh: {identified_by: ep}}]");
        h.Store.RegisterSeries(h.Owner, "Fresh");
        await WithoutPython(h);
        const string other = "Other.S01E01.720p.HDTV.x264-AAA", fresh = "Fresh.S01E01.720p.HDTV.x264-AAA";
        var record = await RunTask(h, "fixture_task", [other, fresh, Second]);
        // Withheld, never submitted; the plan records why among the entry's evidence.
        Assert.Equal("blocked", Entry(record, other).GetProperty("status").GetString());
        Assert.Equal("blocked", Entry(record, fresh).GetProperty("status").GetString());
        var plan = await Simulate(h, other, fresh);
        Assert.Contains("native-series-identity-missing", Issues(plan, other));
        Assert.Contains("native-history-not-established", Issues(plan, fresh));
        Assert.Equal("submitted", Entry(record, Second).GetProperty("status").GetString());
        Assert.Equal(1, Adds(h));
    }

    [Fact]
    public async Task S1_AConfiguredPythonLibraryThatCannotBeReadNeverFallsBackToNativeHistory()
    {
        await using var h = await Harness.Start();
        File.Delete(h.Fixture.DatabasePath);
        await h.Restart();
        h.Feed.Titles = [Second];
        using var response = await h.Client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" });
        var text = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode)
            Assert.DoesNotContain(JsonDocument.Parse(text).RootElement.GetProperty("entries").EnumerateArray(),
                e => e.GetProperty("status").GetString() == "eligible");
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S1_AMovieRuleOfAnInstallationThatImportedPythonHistoryIsNotEvaluatedAsEmpty()
    {
        await using var h = await Harness.Start(tasks: "tasks: {fixture_task: {template: base, rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true}, " +
            "movie_task: {rss: 'https://fixture.invalid/movies', seen: false, retry_failed: false, seen_movies: strict, quality: 720p+, transmission: true}}");
        await WithoutPython(h);
        // An import that recorded the series only, as one before S1C did: no shared history.
        h.Sql(h.State, "DELETE FROM native_shared_history");
        using var response = await h.Client.PostAsJsonAsync("/api/simulation/run",
            new { task = "movie_task", rssXml = "<rss version='2.0'><channel><title>F</title><item><title>Fixture.Movie.2020.1080p</title><link>https://fixture.invalid/m</link></item></channel></rss>" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        var entry = JsonDocument.Parse(text).RootElement.GetProperty("entries")[0];
        Assert.NotEqual("accepted", entry.GetProperty("decision").GetString());
        Assert.Contains("native-movie-history-not-imported", entry.GetProperty("unsupportedRules").EnumerateArray().Select(i => i.GetString()));
    }
}
