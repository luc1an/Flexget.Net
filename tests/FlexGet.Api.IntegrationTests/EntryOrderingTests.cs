using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.DecisionPreview;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The ordering modes of the release candidates. The source order is the order of the
    /// Python FlexGet 3.22.6 compatible pipeline; the quality-first order is a
    /// presentation order. Neither mode changes a candidate identity, a decision, a
    /// reason or a provenance trail.
    /// </summary>
    public sealed class EntryOrderingTests
    {
        private const string Clock = "2026-10-26T12:00:00Z";
        /// <summary>A task with a Transmission block, so that a confirmed execution can run.</summary>
        private static void Seed(ApiFixture fixture)
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'",
                "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true"));
        }
        private static string Feed(params string[] titles) => "<rss version='2.0'><channel><title>Fixture</title>" +
            string.Concat(titles.Select((title, index) => "<item><title>" + title + "</title><link>https://fixture.invalid/item" + (index + 1) + "</link></item>")) +
            "</channel></rss>";
        /// <summary>A feed of movie candidates, each with the identifier a movie task needs.</summary>
        private static string MovieFeed(params string[] titles) => "<rss version='2.0'><channel><title>Fixture</title>" +
            string.Concat(titles.Select((title, index) => "<item><title>" + title + "</title><link>https://fixture.invalid/movie" + (index + 1) +
                "</link><imdb_id>tt" + (1000000 + index) + "</imdb_id></item>")) + "</channel></rss>";
        /// <summary>A movie task, so that the movie candidates are evaluated as movies.</summary>
        private static void SeedMovie(ApiFixture fixture)
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    transmission: true\n" +
                "    seen: false\n    retry_failed: false\n    seen_movies: strict\n");
        }

        /// <summary>
        /// A movie task whose only accepting rule is a public IMDb watchlist, so
        /// that the duplicate detection of a shared identifier applies.
        /// </summary>
        private static void SeedMovieWatchlist(ApiFixture fixture)
        {
            RssSimulationTests.Seed(fixture);
            File.WriteAllText(fixture.YamlPath, "tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n    transmission: true\n" +
                "    seen: false\n    retry_failed: false\n    seen_movies: strict\n    quality: 720p+\n" +
                "    crossmatch:\n      from:\n        - imdb_watchlist:\n            user_id: ur1234567\n            list: watchlist\n            type: movies\n" +
                "      fields: [imdb_id]\n      action: accept\n");
        }

        /// <summary>A feed of movie candidates that all carry one movie identifier.</summary>
        private static string SharedIdentifierMovieFeed(params string[] titles) => "<rss version='2.0'><channel><title>Fixture</title>" +
            string.Concat(titles.Select((title, index) => "<item><title>" + title + "</title><link>https://fixture.invalid/movie" + (index + 1) +
                "</link><imdb_id>tt1234567</imdb_id></item>")) + "</channel></rss>";

        /// <summary>A watchlist that contains the identifier of the fixture movie.</summary>
        private sealed class Watchlist : IImdbWatchlistSource
        {
            public ImdbWatchlistSnapshot Read(ImdbWatchlistConfiguration configuration, CancellationToken cancellation, bool refresh = false) =>
                new(new HashSet<string>(StringComparer.Ordinal) { "tt1234567" });
        }

        private static WebApplicationFactory<Program> MovieFactory(ApiFixture fixture) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IImdbWatchlistSource>(); services.AddSingleton<IImdbWatchlistSource>(new Watchlist());
                }));

        private static async Task<JsonElement> Run(HttpClient client, string xml, string? ordering = null)
        {
            using var response = ordering is null
                ? await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = Clock })
                : await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = xml, simulationTime = Clock, orderingMode = ordering });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        private static string[] Ids(JsonElement report) => report.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
        private static string[] Decisions(JsonElement report) => report.GetProperty("entries").EnumerateArray()
            .OrderBy(e => e.GetProperty("sourceIndex").GetInt32())
            .Select(e => e.GetProperty("decision").GetString() + ":" + e.GetProperty("reason").GetString()).ToArray();

        [Fact]
        public async Task TheDefaultOrderingModeKeepsTheSourceOrder()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var report = await Run(client, Feed("Show S01E01 720p", "Show S01E01 1080p", "Show S01E02 720p", "Show S01E02 480p"));
            Assert.Equal("python-compatible", report.GetProperty("orderingMode").GetString());
            Assert.Equal(new[] { "E1", "E2", "E3", "E4" }, Ids(report));
            Assert.Equal(new[] { 1, 2, 3, 4 }, report.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("sourceIndex").GetInt32()));
        }

        [Fact]
        public async Task TheQualityFirstOrderingModeRanksTheCandidatesByQuality()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var xml = Feed("Show S01E01 720p", "Show S01E01 1080p", "Show S01E02 720p", "Show S01E02 480p");
            var source = await Run(client, xml);
            var quality = await Run(client, xml, "quality-first");
            Assert.Equal("quality-first", quality.GetProperty("orderingMode").GetString());
            // The better quality is listed first and the equal quality keeps the source order.
            Assert.Equal(new[] { "E2", "E1", "E3", "E4" }, Ids(quality));
            // The ordering never changes a decision or a reason of a candidate.
            Assert.Equal(Decisions(source), Decisions(quality));
        }

        [Fact]
        public async Task EqualQualityCandidatesKeepTheirSourceOrder()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var report = await Run(client, Feed("Show S01E01 720p", "Show S01E02 720p", "Show S01E03 720p"), "quality-first");
            Assert.Equal(new[] { "E1", "E2", "E3" }, Ids(report));
        }

        [Fact]
        public async Task RejectedBlockedAndUnmatchedCandidatesStayVisible()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var report = await Run(client, Feed("Show S01E01 720p", "Some Other Release", "Show S01E01 1080p"), "quality-first");
            // Every candidate stays listed. The candidate without a known quality is last.
            Assert.Equal(new[] { "E3", "E1", "E2" }, Ids(report));
            Assert.Equal(3, report.GetProperty("entries").GetArrayLength());
            var unmatched = report.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "E2");
            Assert.Equal("unmatched", unmatched.GetProperty("subscription").GetString());
            Assert.Equal("undecided", unmatched.GetProperty("decision").GetString());
        }

        [Fact]
        public async Task RepeatedFeedItemsKeepTheirOwnIdentity()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var report = await Run(client, Feed("Show S01E01 720p", "Show S01E01 720p", "Show S01E01 1080p"), "quality-first");
            Assert.Equal(new[] { "E3", "E1", "E2" }, Ids(report));
            Assert.Equal(new[] { 1, 2, 3 }, report.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("sourceIndex").GetInt32()).OrderBy(index => index));
        }

        [Fact]
        public async Task TheOrderingIsDeterministicAcrossRepeatedRuns()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var xml = Feed("Show S01E01 720p", "Show S01E01 1080p", "Show S01E02 720p");
            var first = await Run(client, xml, "quality-first");
            var second = await Run(client, xml, "quality-first");
            Assert.Equal(first.GetRawText(), second.GetRawText());
            var source = await Run(client, xml);
            Assert.Equal(new[] { "E1", "E2", "E3" }, Ids(source));
        }

        [Fact]
        public async Task MovieCandidatesAreOrderedByTheRequestedMode()
        {
            using var fixture = new ApiFixture(); SeedMovie(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var xml = MovieFeed("Fixture.Movie.2020.720p", "Fixture.Movie.2020.1080p", "Fixture.Movie.2020.480p");
            var source = await Run(client, xml);
            Assert.Equal(new[] { "E1", "E2", "E3" }, Ids(source));
            var quality = await Run(client, xml, "quality-first");
            Assert.Equal(new[] { "E2", "E1", "E3" }, Ids(quality));
            // The candidates keep their identity and their decision.
            Assert.Equal(Decisions(source), Decisions(quality));
            Assert.All(quality.GetProperty("entries").EnumerateArray(), e => Assert.True(e.GetProperty("sourceIndex").GetInt32() >= 1));
        }

        [Fact]
        public async Task AnUnknownOrderingModeIsRejected()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/simulation/run", new { task = "fixture_task", rssXml = Feed("Show S01E01 720p"), simulationTime = Clock, orderingMode = "latest" });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("ordering-mode-not-supported", body);
            Assert.DoesNotContain("Show", body);
        }

        private sealed class ConfiguredFeed : IConfiguredRssFetcher
        {
            public string[] Titles = [];
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) =>
                Encoding.UTF8.GetBytes(EntryOrderingTests.Feed(Titles));
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public readonly List<string> Urls = [];
            /// <summary>The address whose acquisition fails, when a candidate must fail.</summary>
            public string? Fail;
            /// <summary>The addresses whose candidates share one torrent payload.</summary>
            public string[]? SamePayload;
            public ITorrentPayload Acquire(string url, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested(); Urls.Add(url);
                if (Fail is not null && url.EndsWith(Fail, StringComparison.Ordinal)) throw new ExecutionProblem("torrent-request-failed");
                // Every candidate owns its own payload, so the reservation of one
                // candidate never blocks another candidate.
                var name = SamePayload is not null && SamePayload.Any(p => url.EndsWith(p, StringComparison.Ordinal))
                    ? "Show.S01E01.720p.mkv"
                    : "Show." + url[(url.LastIndexOf("item", StringComparison.Ordinal) + 4)..] + ".mkv";
                return TorrentMetainfo.Parse(TransmissionTests.Metainfo(name));
            }
        }

        /// <summary>
        /// Records the sequence of the Transmission submissions of a confirmed execution, so
        /// that a test can prove the order of the submissions and not only their number.
        /// </summary>
        private sealed class RecordingTransmissionClient(ITransmissionClient inner) : ITransmissionClient
        {
            /// <summary>The hashes of the submitted payloads, in the order of the submissions.</summary>
            public readonly List<string> Added = [];
            public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken cancellation) => inner.Verify(settings, cancellation);
            public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken cancellation) => inner.Find(settings, hash, cancellation);
            public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken cancellation)
            {
                Added.Add(payload.Hash);
                return inner.Add(settings, payload, session, cancellation);
            }
        }

        /// <summary>The info hash of the payload that the acquirer builds for one feed item.</summary>
        private static string PayloadHash(int item) => TorrentMetainfo.Parse(TransmissionTests.Metainfo("Show." + item + ".mkv")).Hash;

        private static WebApplicationFactory<Program> Factory(ApiFixture fixture, ControlledExecutionTests.Rpc rpc, ConfiguredFeed feed, Acquirer acquire, ITransmissionClient? client = null) =>
            fixture.CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
                builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(feed);
                    services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquire);
                    services.RemoveAll<ITransmissionClient>(); services.AddSingleton(client ?? rpc.Client);
                });
            });

        private static async Task<JsonElement> Plan(HttpClient client, string? ordering = null)
        {
            using var response = ordering is null
                ? await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task" })
                : await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task", orderingMode = ordering });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        [Fact]
        public async Task TheExecutionPreviewUsesTheOrderOfTheRequestedMode()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E02 1080p", "Show S01E03 480p"] };
            using var factory = Factory(fixture, rpc, feed, new Acquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var source = await Plan(client);
            Assert.Equal("python-compatible", source.GetProperty("orderingMode").GetString());
            Assert.Equal(new[] { "E1", "E2", "E3" }, source.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            var quality = await Plan(client, "quality-first");
            Assert.Equal("quality-first", quality.GetProperty("orderingMode").GetString());
            Assert.Equal(new[] { "E2", "E1", "E3" }, quality.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
        }

        [Fact]
        public async Task TheExecutionPreviewRejectsAnUnknownOrderingMode()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p"] };
            using var factory = Factory(fixture, rpc, feed, new Acquirer());
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            using var response = await client.PostAsJsonAsync("/api/execution/plan", new { task = "fixture_task", orderingMode = "latest" });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("ordering-mode-not-supported", await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task AConfirmedExecutionSubmitsTheCandidatesInTheOrderOfThePreview()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            // Two candidates of one episode and one candidate of another episode. The lower
            // quality of the first episode is rejected, so a candidate of the preview and a
            // candidate of the re-evaluation are not interchangeable.
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E01 1080p", "Show S01E02 480p"] };
            var acquire = new Acquirer();
            using var factory = Factory(fixture, rpc, feed, acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            Assert.Equal(new[] { "E2", "E1", "E3" }, plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            // The receipt keeps the order of the preview and the identity of every candidate.
            Assert.Equal("quality-first", record.GetProperty("orderingMode").GetString());
            Assert.Equal(new[] { "E2", "E1", "E3" }, record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            var statuses = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("status").GetString()!);
            Assert.Equal("submitted", statuses["E2"]); Assert.Equal("filtered-out", statuses["E1"]); Assert.Equal("submitted", statuses["E3"]);
            // The acquisition followed the order of the preview.
            Assert.Equal(new[] { "https://fixture.invalid/item2", "https://fixture.invalid/item3" }, acquire.Urls);
            Assert.Equal(2, rpc.Adds);
            // The durable receipt keeps the mode and the order of the preview.
            var history = JsonDocument.Parse(await client.GetStringAsync("/api/execution/history")).RootElement;
            var stored = Assert.Single(history.EnumerateArray().ToArray());
            Assert.Equal("quality-first", stored.GetProperty("orderingMode").GetString());
            Assert.Equal(new[] { "E2", "E1", "E3" }, stored.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
        }

        /// <summary>
        /// The ordering mode is a presentation order only. A confirmed execution always
        /// acquires and submits the candidates in the canonical numeric source order of
        /// the feed, so the twelfth candidate follows the second one. The receipt keeps
        /// the presentation order of the preview.
        /// </summary>
        [Fact]
        public async Task TheExecutionPriorityIsTheCanonicalSourceOrderAndNotThePresentationOrder()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var submissions = new RecordingTransmissionClient(rpc.Client);
            // Twelve candidates of two episodes. Only the second candidate and the twelfth
            // candidate are eligible: the twelfth candidate is the best release of episode
            // twelve and the second candidate is the only release of episode two. The ten
            // other candidates are the inferior releases of episode twelve, so every
            // candidate of the feed is decided and visible, but only the two eligible ones
            // ever reach the execution. The fixture therefore keeps the re-evaluation of
            // the confirmed execution inside the bounded match budget of the parser.
            //
            // The two eligible candidates are the ones that distinguish the orders. The
            // preview presents the twelfth candidate first, because it has the best
            // quality, and a string order of the identifiers puts "E12" before "E2" as
            // well. Only the numeric source order of the feed puts the second candidate
            // before the twelfth one.
            var titles = Enumerable.Range(1, 12).Select(i => i switch
            {
                2 => "Show S01E02 720p",
                12 => "Show S01E12 1080p",
                _ => "Show S01E12 480p"
            }).ToArray();
            var feed = new ConfiguredFeed { Titles = titles };
            var acquire = new Acquirer();
            using var factory = Factory(fixture, rpc, feed, acquire, submissions);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            var planned = plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(12, planned.Length);
            // The presentation order of the preview shows the best quality first, so the
            // preview order and the source order of the candidates differ.
            Assert.Equal(new[] { "E12", "E2", "E1" }.Concat(Enumerable.Range(3, 9).Select(i => "E" + i)).ToArray(), planned);
            // The planned status of every candidate is reported with a failure, so a broken
            // run names the candidate that was skipped and the status that skipped it.
            var plannedStatuses = string.Join(", ", plan.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("id").GetString() + "=" + e.GetProperty("status").GetString()));
            // Exactly the two candidates that distinguish the orders are eligible, and the
            // preview lists them in its own presentation order.
            var eligible = plan.GetProperty("entries").EnumerateArray()
                .Where(e => e.GetProperty("status").GetString() == "eligible")
                .Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.True(eligible.SequenceEqual(new[] { "E12", "E2" }),
                $"eligible=[{string.Join(", ", eligible)}] planned=[{plannedStatuses}]");
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            // The outcome of every candidate is reported with a failure, so a broken run
            // names the candidate that did not reach Transmission and why.
            var outcomes = string.Join(", ", record.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("id").GetString() + "=" + e.GetProperty("status").GetString() + ":" + e.GetProperty("reason").GetString()));
            // A candidate that the plan reported as eligible must be submitted. The
            // re-evaluation of a confirmed execution can lose one candidate to the bounded
            // match budget of the series parser: the parse reports OperationLimit, the
            // offline pipeline rejects the preview with pipeline:offline-subset-unsupported
            // and the candidate is reported as execution-entry-no-longer-eligible. Such a
            // loss is never a tolerated outcome of this test, because the test proves the
            // relative order of two candidates and it needs both of them. The diagnostic
            // reports the candidate, its reason, the plan and the outcomes of the run, so
            // an expired budget is reported instead of hidden.
            var lost = record.GetProperty("entries").EnumerateArray()
                .Where(e => eligible.Contains(e.GetProperty("id").GetString()!) && e.GetProperty("status").GetString() != "submitted")
                .Select(e => e.GetProperty("id").GetString() + "=" + e.GetProperty("status").GetString() + ":" + e.GetProperty("reason").GetString())
                .ToArray();
            Assert.True(lost.Length == 0,
                $"the execution lost an eligible candidate: [{string.Join(", ", lost)}] planned=[{plannedStatuses}] outcomes=[{outcomes}] acquired=[{string.Join(", ", acquire.Urls)}]");
            var entries = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e);
            // Both candidates that distinguish the orders are submitted, and every other
            // candidate of the feed stays out of the execution.
            Assert.Equal("submitted", entries["E2"].GetProperty("status").GetString());
            Assert.Equal("submitted", entries["E12"].GetProperty("status").GetString());
            Assert.All(record.GetProperty("entries").EnumerateArray()
                .Where(e => e.GetProperty("id").GetString() is not ("E2" or "E12")),
                e => Assert.Equal("filtered-out", e.GetProperty("status").GetString()));
            // The acquisition follows the numeric source order of the candidates: the
            // second candidate is acquired before the twelfth one. The preview presents
            // the twelfth candidate first and a string order of the identifiers would do
            // the same, so neither of them can produce this sequence.
            Assert.Equal(new[] { "https://fixture.invalid/item2", "https://fixture.invalid/item12" }, acquire.Urls);
            // The submission follows the same order, and every candidate is submitted with
            // the payload of its own source position.
            Assert.Equal(new[] { PayloadHash(2), PayloadHash(12) }, submissions.Added);
            Assert.Equal(2, rpc.Adds);
            Assert.Equal(PayloadHash(2), entries["E2"].GetProperty("infoHash").GetString());
            Assert.Equal(PayloadHash(12), entries["E12"].GetProperty("infoHash").GetString());
            // The reservation of a candidate is bound to the identity of the candidate and
            // not to its position in the receipt, so the reservation of one candidate never
            // blocked the reservation of the other one.
            var ledger = factory.Services.GetRequiredService<IExecutionHistoryStore>();
            var execution = record.GetProperty("id").GetString()!;
            Assert.NotNull(ledger.Endpoint(execution, "E2"));
            Assert.NotNull(ledger.Endpoint(execution, "E12"));
            // The receipt keeps the presentation order of the preview.
            Assert.Equal(planned, record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
        }

        /// <summary>
        /// The presentation order of a receipt never changes the identity of a candidate.
        /// The re-evaluation of a reordered plan still resolves every candidate by its
        /// identifier, so a candidate never receives the outcome of another candidate.
        /// </summary>
        [Fact]
        public async Task AReorderedPlanNeverAttachesTheEvidenceOfOneCandidateToAnother()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            // The first episode has a lower and a higher quality candidate. The quality
            // first order presents the higher quality candidate of the second episode
            // before the higher quality candidate of the first episode.
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E01 1080p", "Show S01E02 1080p"] };
            var acquire = new Acquirer();
            using var factory = Factory(fixture, rpc, feed, acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            var planned = plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(new[] { "E2", "E3", "E1" }, planned);
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            // Every candidate keeps its own title and its own outcome.
            var entries = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e);
            Assert.Equal("Show S01E01 1080p", entries["E2"].GetProperty("title").GetString());
            Assert.Equal("Show S01E01 720p", entries["E1"].GetProperty("title").GetString());
            Assert.Equal("Show S01E02 1080p", entries["E3"].GetProperty("title").GetString());
            Assert.Equal("submitted", entries["E2"].GetProperty("status").GetString());
            Assert.Equal("filtered-out", entries["E1"].GetProperty("status").GetString());
            Assert.Equal("submitted", entries["E3"].GetProperty("status").GetString());
            // The acquisition follows the source order, so the second episode is acquired
            // before the first one and the first one is never acquired at all.
            Assert.Equal(new[] { "https://fixture.invalid/item2", "https://fixture.invalid/item3" }, acquire.Urls);
        }

        /// <summary>
        /// A failed candidate of a reordered plan never changes the order of the receipt
        /// and never changes the outcome of the other candidates.
        /// </summary>
        [Fact]
        public async Task AFailedCandidateOfAReorderedPlanKeepsTheOrderAndTheOutcomesOfTheReceipt()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E02 1080p", "Show S01E03 1080p"] };
            var acquire = new Acquirer { Fail = "item2" };
            using var factory = Factory(fixture, rpc, feed, acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            var planned = plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(new[] { "E2", "E3", "E1" }, planned);
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            // The receipt keeps the order of the preview.
            Assert.Equal(planned, record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            var statuses = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("status").GetString()!);
            // The failed candidate is the one of the source position that failed.
            Assert.Equal("failed", statuses["E2"]);
            Assert.Equal("submitted", statuses["E3"]);
            Assert.Equal("submitted", statuses["E1"]);
            Assert.Equal("partial", record.GetProperty("status").GetString());
        }

        /// <summary>
        /// An uncertain Transmission add of a reordered plan keeps the presentation
        /// order of the receipt and never changes the outcome of the other
        /// candidates.
        /// </summary>
        [Fact]
        public async Task AnUncertainAddOfAReorderedPlanKeepsTheOrderAndTheOutcomesOfTheReceipt()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            rpc.FailAfterAdd = true;
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E02 1080p", "Show S01E03 1080p"] };
            var acquire = new Acquirer();
            using var factory = Factory(fixture, rpc, feed, acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            var planned = plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(new[] { "E2", "E3", "E1" }, planned);
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            // The receipt keeps the order of the preview.
            Assert.Equal(planned, record.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            // Every candidate that was submitted reports the uncertain outcome.
            var statuses = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("status").GetString()!);
            Assert.Equal("reconciliation-required", statuses["E2"]);
            Assert.Equal("reconciliation-required", statuses["E3"]);
            Assert.Equal("reconciliation-required", statuses["E1"]);
            Assert.Equal("reconciliation-required", record.GetProperty("status").GetString());
        }

        /// <summary>
        /// Two candidates that share one movie identifier are decided by their
        /// source position, never by the presentation order. The candidate of the
        /// lowest source position is the accepted one in every mode.
        /// </summary>
        [Fact]
        public async Task ASharedMovieIdentifierIsDecidedByTheSourcePositionInEveryMode()
        {
            using var fixture = new ApiFixture(); SeedMovieWatchlist(fixture);
            using var factory = MovieFactory(fixture);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // Both candidates carry one movie identifier. The second one is the
            // duplicate of the first one.
            var xml = SharedIdentifierMovieFeed("Fixture.Movie.2020.720p", "Fixture.Movie.2020.1080p");
            foreach (var ordering in new[] { null, "quality-first" })
            {
                var report = await Run(client, xml, ordering);
                var entries = report.GetProperty("entries").EnumerateArray().ToArray();
                Assert.Equal(2, entries.Length);
                // The candidate of the lowest source position is the accepted one, in
                // every presentation order.
                var accepted = Assert.Single(entries, e => e.GetProperty("decision").GetString() == "accepted");
                Assert.Equal("E1", accepted.GetProperty("id").GetString());
                var rejected = Assert.Single(entries, e => e.GetProperty("decision").GetString() == "rejected");
                Assert.Equal("E2", rejected.GetProperty("id").GetString());
                Assert.Equal("state-DuplicateMovie", rejected.GetProperty("reason").GetString());
            }
        }

        /// <summary>
        /// A duplicate reservation is won by the candidate of the lowest source
        /// position, never by the candidate that the presentation order shows
        /// first. The presentation of a receipt never decides which candidate is
        /// submitted.
        /// </summary>
        [Fact]
        public async Task ADuplicateReservationIsWonByTheCandidateOfTheLowestSourcePosition()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            // Two candidates of two episodes that carry one torrent payload. The
            // reservation of that payload is won by exactly one candidate.
            var feed = new ConfiguredFeed { Titles = ["Show S01E01 720p", "Show S01E02 1080p"] };
            var acquire = new Acquirer { SamePayload = ["item1", "item2"] };
            using var factory = Factory(fixture, rpc, feed, acquire);
            using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var plan = await Plan(client, "quality-first");
            // The presentation shows the better quality candidate first.
            Assert.Equal(new[] { "E2", "E1" }, plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            using var response = await client.PostAsJsonAsync("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
            var record = JsonDocument.Parse(text).RootElement;
            var statuses = record.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("status").GetString()!);
            // The candidate of the lowest source position wins the reservation in
            // every presentation mode.
            Assert.Equal("submitted", statuses["E1"]);
            Assert.Equal("native-receipt-present", statuses["E2"]);
            Assert.Equal(1, rpc.Adds);
        }

        /// <summary>
        /// A candidate of an unmatched series is ranked by the proper count of the
        /// parsed inventory identity, exactly like its quality. The parsed title
        /// supplies the count, so the ranking of the unmatched candidates follows it.
        /// </summary>
        [Fact]
        public async Task TheUnmatchedCandidatesAreRankedByTheirParsedProperCount()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            // The series of the task is "Show". These titles belong to no configured
            // series, and the second one carries a proper marker in its title.
            var xml = Feed("Zebra S01E01 720p", "Zebra S01E02 PROPER 720p");
            var report = await Run(client, xml, "quality-first");
            var entries = report.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(2, entries.Length);
            // Both candidates are unmatched and carry the same quality.
            Assert.All(entries, e => Assert.Equal("unmatched", e.GetProperty("subscription").GetString()));
            Assert.All(entries, e => Assert.Equal("720p", e.GetProperty("quality").GetString()));
            // The candidate with the parsed proper count is ranked first.
            Assert.Equal("E2", entries[0].GetProperty("id").GetString());
            Assert.Equal("E1", entries[1].GetProperty("id").GetString());
            // The order of the mode that keeps the feed order is unchanged.
            var source = await Run(client, xml);
            Assert.Equal(new[] { "E1", "E2" }, source.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
        }

        /// <summary>
        /// A candidate of a matched series is ranked by the proper count of its
        /// matched identity.
        /// </summary>
        [Fact]
        public async Task TheMatchedCandidatesAreRankedByTheirProperCount()
        {
            using var fixture = new ApiFixture(); Seed(fixture);
            using var factory = fixture.CreateFactory(); using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
            var xml = Feed("Show S01E01 720p", "Show S01E02 PROPER 720p");
            var report = await Run(client, xml, "quality-first");
            var entries = report.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(2, entries.Length);
            Assert.All(entries, e => Assert.Equal("matched", e.GetProperty("subscription").GetString()));
            // The candidate with the proper count is ranked first.
            Assert.Equal("E2", entries[0].GetProperty("id").GetString());
            Assert.Equal("E1", entries[1].GetProperty("id").GetString());
        }
    }
}

