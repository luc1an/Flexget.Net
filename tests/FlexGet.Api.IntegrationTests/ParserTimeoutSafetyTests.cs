using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Execution;
using FlexGet.Api.Simulation;
using FlexGet.ConfigurationPreview;
using FlexGet.DecisionPreview;
using FlexGet.Notifications;
using FlexGet.Rss;
using FlexGet.SeriesParsing;
using FlexGet.StatefulCompatibility;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed class ParserTimeoutSafetyTests
{
    private const string Xml = "<rss version='2.0'><channel><item><title>Show S01E01 720p</title><link>https://fixture.invalid/item1</link></item><item><title>Show S01E02 1080p</title><link>https://fixture.invalid/item2</link></item></channel></rss>";
    private static readonly DateTimeOffset Clock = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed class Parser(SeriesParsePhase phase) : ISeriesParseSource
    {
        public bool Enabled = true;
        public readonly List<(int Ordinal, SeriesParsePhase Phase)> Calls = [];
        public SeriesParseResult Parse(int ordinal, SeriesParsePhase actual, string? title, string? name,
            SeriesParseOptions? options, SeriesParseLimits? limits, CancellationToken cancellation)
        {
            Calls.Add((ordinal, actual));
            return Enabled && ordinal == 1 && actual == phase ? new(SeriesParseStatus.OperationLimit, null)
                : OfflineSeriesParser.Parse(title, name, options, limits, cancellation);
        }
    }

    private sealed class Feed : IConfiguredRssFetcher
    {
        public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) => Encoding.UTF8.GetBytes(Xml);
    }
    private sealed class Acquirer : ITorrentAcquirer
    {
        public readonly List<string> Urls = [];
        public Action? Before;
        public ITorrentPayload Acquire(string url, CancellationToken cancellation)
        {
            Urls.Add(url); Before?.Invoke();
            return TorrentMetainfo.Parse(TransmissionTests.Metainfo("Show." + url[^1] + ".mkv"));
        }
    }
    private sealed class Transmission(ITransmissionClient inner) : ITransmissionClient
    {
        public Action? BeforeVerify;
        public Task<TransmissionSession> Verify(TransmissionSettings settings, CancellationToken token) { BeforeVerify?.Invoke(); return inner.Verify(settings, token); }
        public Task<TorrentSubmission?> Find(TransmissionSettings settings, string hash, CancellationToken token) => inner.Find(settings, hash, token);
        public Task<TorrentSubmission> Add(TransmissionSettings settings, ITorrentPayload payload, TransmissionSession session, CancellationToken token) => inner.Add(settings, payload, session, token);
    }
    private sealed class Ledger(ExecutionHistoryStore inner) : IExecutionHistoryStore
    {
        public readonly List<string> Reservations = [];
        public IDisposable AcquireExecutionLease() => inner.AcquireExecutionLease();
        public void EnsureOwnership() => inner.EnsureOwnership();
        public string Identity(string value) => inner.Identity(value);
        public void Save(string owner, ExecutionRecord record) => inner.Save(owner, record);
        public ExecutionRecord? Get(string owner, string id) => inner.Get(owner, id);
        public ExecutionRecord[] List(string owner) => inner.List(owner);
        public ExecutionHistoryPage Query(string owner, ExecutionHistoryFilter filter, int page, int perPage) => inner.Query(owner, filter, page, perPage);
        public bool Reserve(string[] identities, string executionId, string entryId, string hash, string endpoint, SubmissionIntent? intent = null)
        { Reservations.Add(entryId); return inner.Reserve(identities, executionId, entryId, hash, endpoint, intent); }
        public bool BeginRemoteSubmission(string owner, ExecutionRecord record, string entryId, string[] identities) => inner.BeginRemoteSubmission(owner, record, entryId, identities);
        public void SaveOutcome(string owner, ExecutionRecord record, string entryId, IntentOutcome outcome, string[]? release = null) => inner.SaveOutcome(owner, record, entryId, outcome, release);
        public void Release(string[] identities, string executionId, string entryId) => inner.Release(identities, executionId, entryId);
        public bool HasIdentity(string identity) => inner.HasIdentity(identity);
        public string? Endpoint(string executionId, string entryId) => inner.Endpoint(executionId, entryId);
        public void SaveStateKeys(string owner, string executionId, string entryId, string[] keys) => inner.SaveStateKeys(owner, executionId, entryId, keys);
        public string[]? StateKeys(string owner, string executionId, string entryId) => inner.StateKeys(owner, executionId, entryId);
        public void SaveIntent(string owner, NotificationIntent intent) => inner.SaveIntent(owner, intent);
        public void BeginRegistration(string owner, string executionId) => inner.BeginRegistration(owner, executionId);
        public void Complete(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents) => inner.Complete(owner, record, intents);
        public void CompleteWithInterruptedRegistration(string owner, ExecutionRecord record, IReadOnlyList<NotificationIntent> intents) => inner.CompleteWithInterruptedRegistration(owner, record, intents);
        public void SaveAttempt(string owner, NotificationAttempt attempt) => inner.SaveAttempt(owner, attempt);
        public NotificationAttempt[] Attempts(string owner, string executionId) => inner.Attempts(owner, executionId);
    }

    private static void Seed(ApiFixture fixture)
    {
        RssSimulationTests.Seed(fixture);
        File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace("rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true"));
    }
    private static WebApplicationFactory<Program> Factory(ApiFixture fixture, Parser parser, Acquirer acquirer, Transmission transmission) =>
        fixture.CreateFactory().WithWebHostBuilder(builder => {
            builder.UseSetting("FLEXGET_TRANSMISSION_ENABLED", "true");
            builder.UseSetting("FLEXGET_TRANSMISSION_RPC_URL", "http://127.0.0.1:9091/transmission/rpc");
            builder.ConfigureServices(services => {
                services.AddSingleton<ISeriesParseSource>(parser);
                services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(new Feed());
                services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(acquirer);
                services.RemoveAll<ITransmissionClient>(); services.AddSingleton<ITransmissionClient>(transmission);
                services.RemoveAll<IExecutionHistoryStore>();
                services.AddSingleton<ExecutionHistoryStore>(); services.AddSingleton<Ledger>();
                services.AddSingleton<IExecutionHistoryStore>(sp => sp.GetRequiredService<Ledger>());
                // The fault-observation decorator wraps the receipt interface only. The host
                // discovers schedules through the same underlying native ledger instance.
                services.RemoveAll<IScheduleDiscovery>();
                services.AddSingleton<IScheduleDiscovery>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                services.RemoveAll<FlexGet.Scheduling.IScheduleRepository>();
                services.AddSingleton<FlexGet.Scheduling.IScheduleRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                services.RemoveAll<FlexGet.Scheduling.IScheduleGrantRepository>();
                services.AddSingleton<FlexGet.Scheduling.IScheduleGrantRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
                services.RemoveAll<IScheduleRecoveryRepository>();
                services.AddSingleton<IScheduleRecoveryRepository>(sp => sp.GetRequiredService<ExecutionHistoryStore>());
            });
        });
    private static async Task<JsonElement> Post(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Theory]
    [InlineData(SeriesParsePhase.History, "python-compatible")]
    [InlineData(SeriesParsePhase.History, "quality-first")]
    [InlineData(SeriesParsePhase.Decision, "python-compatible")]
    [InlineData(SeriesParsePhase.Decision, "quality-first")]
    [InlineData(SeriesParsePhase.Inventory, "python-compatible")]
    [InlineData(SeriesParsePhase.Inventory, "quality-first")]
    public async Task SimulationAndPlanningRetainCandidateLocalFailures(SeriesParsePhase phase, string ordering)
    {
        using var fixture = new ApiFixture(); Seed(fixture);
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        var parser = new Parser(phase); var acquirer = new Acquirer();
        using var factory = Factory(fixture, parser, acquirer, new(rpc.Client));
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var simulation = await Post(client, "/api/simulation/run", new { task = "fixture_task", rssXml = Xml, simulationTime = Clock, orderingMode = ordering });
        var entries = simulation.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal("rejected", entries["E1"].GetProperty("decision").GetString());
        Assert.Equal("series-timeout", entries["E1"].GetProperty("reason").GetString());
        Assert.Contains(entries["E1"].GetProperty("trace").EnumerateArray(), e => e.GetString() == "series:series-timeout");
        Assert.Contains(entries["E1"].GetProperty("unsupportedRules").EnumerateArray(), e => e.GetString() == "series-timeout");
        Assert.Equal("accepted", entries["E2"].GetProperty("decision").GetString());
        Assert.Equal(2, entries["E2"].GetProperty("sourceIndex").GetInt32());
        Assert.Contains((1, phase), parser.Calls);
        var plan = await Post(client, "/api/execution/plan", new { task = "fixture_task", orderingMode = ordering });
        var planned = plan.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal("blocked", planned["E1"].GetProperty("status").GetString());
        Assert.Equal("eligible", planned["E2"].GetProperty("status").GetString());
        var receipt = await Post(client, "/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
        Assert.Equal("submitted", receipt.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "E2").GetProperty("status").GetString());
        Assert.Equal(new[] { "E2" }, factory.Services.GetRequiredService<Ledger>().Reservations);
        Assert.Equal(new[] { "https://fixture.invalid/item2" }, acquirer.Urls);
        Assert.Equal(1, rpc.Adds);
    }

    [Theory]
    [InlineData("confirmation", "python-compatible")]
    [InlineData("confirmation", "quality-first")]
    [InlineData("acquisition", "python-compatible")]
    [InlineData("acquisition", "quality-first")]
    [InlineData("reservation", "python-compatible")]
    [InlineData("reservation", "quality-first")]
    public async Task ConfirmationTimeoutCannotAcquireReservationOrSubmit(string boundary, string ordering)
    {
        using var fixture = new ApiFixture(); Seed(fixture);
        await using var rpc = await ControlledExecutionTests.Rpc.Start();
        var parser = new Parser(SeriesParsePhase.Inventory) { Enabled = false };
        var acquirer = new Acquirer(); var transmission = new Transmission(rpc.Client);
        using var factory = Factory(fixture, parser, acquirer, transmission);
        using var client = await SeriesEndpointTests.Login(factory); await RssSimulationTests.Token(client);
        var plan = await Post(client, "/api/execution/plan", new { task = "fixture_task", orderingMode = ordering });
        Assert.All(plan.GetProperty("entries").EnumerateArray(), e => Assert.Equal("eligible", e.GetProperty("status").GetString()));
        if (boundary == "confirmation") parser.Enabled = true;
        if (boundary == "acquisition") acquirer.Before = () => parser.Enabled = true;
        if (boundary == "reservation") transmission.BeforeVerify = () => parser.Enabled = true;
        var receipt = await Post(client, "/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
        var entries = receipt.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.NotEqual("submitted", entries["E1"].GetProperty("status").GetString());
        Assert.Equal("submitted", entries["E2"].GetProperty("status").GetString());
        Assert.Equal(new[] { "E2" }, factory.Services.GetRequiredService<Ledger>().Reservations);
        Assert.Equal(1, rpc.Adds);
        Assert.Equal(plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()), receipt.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }
}
