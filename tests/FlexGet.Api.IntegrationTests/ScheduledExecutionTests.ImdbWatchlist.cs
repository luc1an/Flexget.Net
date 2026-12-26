using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using FlexGet.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>
/// Scheduled movie executions that need an IMDb watchlist: the plan capture and the confirmation
/// each refresh it, membership changes and unavailable lists withhold everything, and series
/// tasks never read it. The provider is scripted; IMDb is never contacted.
/// </summary>
public sealed partial class ScheduledExecutionTests
{
    private const string MovieTask = """
        tasks:
          fixture_task:
            rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'
            seen: false
            retry_failed: false
            seen_movies: strict
            quality: 720p+
            imdb_lookup: true
            crossmatch:
              from:
                - imdb_watchlist:
                    user_id: ur1234567
                    list: watchlist
                    type: movies
              fields: [imdb_id]
              action: accept
            transmission: {path: /movies}
        """;

    private const string MovieFeed = "<rss version='2.0'><channel><title>Fixture</title><item><title>Fixture.Movie.2020.1080p</title>" +
        "<link>https://fixture.invalid/torrent0</link><imdb_id>tt1234567</imdb_id></item></channel></rss>";

    /// <summary>
    /// Answers as the test scripts it and keeps the order of reads. Like the real provider, a
    /// refresh replaces the cached snapshot, a failed refresh removes it, and an ordinary read
    /// returns the cached snapshot when there is one.
    /// </summary>
    private sealed class Watchlists : IImdbWatchlistSource
    {
        public int Ordinary, Refreshes;
        public readonly List<char> Order = [];
        public IReadOnlySet<string>? Cached;
        public Func<bool, int, IReadOnlySet<string>> Answer = (_, _) => new HashSet<string> { "tt1234567" };
        public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false)
        {
            Order.Add(refresh ? 'R' : 'O');
            var call = refresh ? ++Refreshes : ++Ordinary;
            if (!refresh && Cached is not null) return new(Cached);
            Cached = null;
            var ids = Answer(refresh, call);
            Cached = ids;
            return new(ids);
        }
    }

    private static readonly IReadOnlySet<string> Listed = new HashSet<string> { "tt1234567" }, Empty = new HashSet<string>();

    [Theory]
    // The plan capture refreshes; the confirmation refreshes again before the eligible entry.
    [InlineData("listed", "submitted", null, 2)]
    // A stale cached membership is never what a scheduled plan reads.
    [InlineData("cached-stale", "submitted", null, 2)]
    [InlineData("empty", "blocked", "imdb-watchlist-no-match", 1)]
    [InlineData("plan-refresh-failed", "blocked", "imdb-watchlist-unavailable", 1)]
    [InlineData("access-challenge", "blocked", "imdb-watchlist-access-challenge", 1)]
    [InlineData("rate-limited", "blocked", "imdb-watchlist-rate-limited", 1)]
    [InlineData("removed-before-confirmation", null, "execution-sources-changed", 2)]
    [InlineData("confirmation-refresh-failed", null, "execution-sources-changed", 2)]
    public async Task AScheduledMovieExecutionRefreshesItsWatchlistAndWithholdsEverythingWithoutIt(string scenario, string? status, string? reason,
        int refreshes)
    {
        var watchlists = new Watchlists();
        watchlists.Answer = (refresh, call) => scenario switch
        {
            "cached-stale" => refresh ? Listed : Empty,
            "empty" => Empty,
            "plan-refresh-failed" => throw new SimulationProblem(502, "imdb-watchlist-unavailable"),
            "access-challenge" => throw new SimulationProblem(502, "imdb-watchlist-access-challenge"),
            "rate-limited" => throw new SimulationProblem(429, "imdb-watchlist-rate-limited"),
            "removed-before-confirmation" => call == 1 ? Listed : Empty,
            "confirmation-refresh-failed" => call == 1 ? Listed : throw new SimulationProblem(502, "imdb-watchlist-unavailable"),
            _ => Listed
        };
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        using var h = new Harness(rpc, services: s => { s.RemoveAll<IImdbWatchlistSource>(); s.AddSingleton<IImdbWatchlistSource>(watchlists); });
        File.WriteAllText(h.Fixture.YamlPath, MovieTask);
        h.Feed.Xml = MovieFeed;
        // An earlier preview left a cached membership that is out of date.
        if (scenario == "cached-stale") watchlists.Cached = Empty;
        var claim = h.Claim();

        var result = await h.Execute(claim);

        Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
        var entry = Assert.Single(h.Store.Get("owner", result.ExecutionId!)!.Entries);
        if (status is not null) Assert.Equal(status, entry.Status);
        if (reason is not null) Assert.Equal(reason, entry.Reason);
        // Exactly the refreshes the scheduled path needs, first: the plan capture, then the confirmation.
        // Only later checks of the same execution read ordinarily, from the snapshot just refreshed.
        Assert.Equal(refreshes, watchlists.Refreshes);
        Assert.Equal(new string('R', refreshes), new string([.. watchlists.Order.Take(refreshes)]));
        Assert.All(watchlists.Order.Skip(refreshes), read => Assert.Equal('O', read));
        var submitted = status == "submitted";
        Assert.Equal(submitted ? 1 : 0, h.Acquirer.Calls);
        Assert.Equal(submitted ? 1 : 0, rpc.Adds);
    }

    [Fact]
    public async Task AScheduledSeriesExecutionNeverReadsAWatchlist()
    {
        var watchlists = new Watchlists();
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        using var h = new Harness(rpc, services: s => { s.RemoveAll<IImdbWatchlistSource>(); s.AddSingleton<IImdbWatchlistSource>(watchlists); });
        var claim = h.Claim();

        var result = await h.Execute(claim);

        Assert.Equal(ScheduleOccurrenceState.Finished, result.State);
        Assert.Equal("submitted", h.Store.Get("owner", result.ExecutionId!)!.Entries[0].Status);
        Assert.Equal((0, 0), (watchlists.Refreshes, watchlists.Ordinary));
        Assert.Equal(1, rpc.Adds);
    }
}
