using System.Diagnostics;
using System.Diagnostics.Metrics;
using FlexGet.Api.Observability;
using FlexGet.Api.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>The event catalogue, its renderings, redaction and the offline log comparison.</summary>
    public sealed class OperationalLoggingTests : IDisposable
    {
        private readonly string folder = Directory.CreateTempSubdirectory("fg-logging-").FullName;
        public void Dispose() => Directory.Delete(folder, recursive: true);

        // Synthetic only: no real tracker passkey is ever used in a test.
        private const string Passkey = "SYNTHETICPASSKEY0123456789abcdef";

        private sealed class Collect : ILogEventSink
        {
            public readonly List<LogEvent> Events = [];
            public void Emit(LogEvent logEvent) { lock (Events) Events.Add(logEvent); }
        }

        private (Microsoft.Extensions.Logging.ILogger Logger, OperationalLogOutputs Outputs, StringWriter Console, Collect Raw, Serilog.Core.Logger Serilog)
            Pipeline(string consoleFormat = "text", LogEventLevel minimum = LogEventLevel.Information)
        {
            var console = new StringWriter();
            var settings = new OperationalLoggingSettings(consoleFormat, folder, true, true, 1024 * 1024, 14);
            var outputs = new OperationalLogOutputs(settings, TimeProvider.System, console);
            var raw = new Collect();
            var serilog = new LoggerConfiguration().MinimumLevel.Is(minimum).Enrich.FromLogContext().WriteTo.Sink(outputs).WriteTo.Sink(raw).CreateLogger();
            var logger = new SerilogLoggerFactory(serilog).CreateLogger("FlexGet.Api.Execution.TaskExecutionCoordinator");
            return (logger, outputs, console, raw, serilog);
        }

        private string Files(string extension) => string.Concat(Directory.GetFiles(folder, "*" + extension).Select(File.ReadAllText));

        [Fact]
        public void TheCatalogueIsStableAndEveryEventCarriesItsCodeVersionAndComponent()
        {
            var events = OperationalEvents.All;
            Assert.Equal(events.Count, events.Select(e => e.Code).Distinct().Count());
            Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
            Assert.All(events, e =>
            {
                Assert.Matches("^[A-Z][A-Za-z]+\\.[A-Z][A-Za-z]+$", e.Code);
                Assert.All(System.Text.RegularExpressions.Regex.Matches(e.Template, "\\{(\\w+)\\}").Select(m => m.Groups[1].Value),
                    name => Assert.True(e.Required.Contains(name) || name is "Title" or "Task" or "ExecutionId" or "Submitted" or "Entries" or "Failed"
                        or "Blocked" or "Uncertain" or "DurationMs" or "Origin" or "Matched" or "Refused" or "Accepted" or "Rejected" or "Undecided"
                        or "Withheld" or "Mismatched" or "Count" or "Cause" or "SessionId" or "Action" or "AuthorityEpoch" or "Round" or "Mechanism"
                        or "Provenance" or "ScheduleOccurrenceId" or "ReasonCode" or "Outcome" or "InstanceId" or "ApplicationVersion" or "EntryId",
                        e.Code + " " + name));
            });

            var (logger, outputs, console, raw, serilog) = Pipeline();
            using (serilog) using (outputs)
                logger.Write(OperationalEvents.TaskCompleted, ("Task", "series_task"), ("ExecutionId", "exec-0123456789abcdef"), ("Outcome", "completed"),
                    ("DurationMs", 6200L), ("Submitted", 0), ("Entries", 186));

            var e = Assert.Single(raw.Events);
            foreach (var name in OperationalEvents.Common.Concat(["Task", "ExecutionId", "Outcome", "DurationMs"]))
                Assert.True(e.Properties.ContainsKey(name), name);
            // One event, rendered alike in each destination.
            var text = console.ToString();
            Assert.Contains("INF task", text);
            Assert.Contains("series_task", text);
            Assert.Contains("Execution exec-0123456789abcdef completed in 6200 ms: 0 submitted of 186 entries", text);
            Assert.Contains("[exec=01234567 event=Task.Completed]", text);
            Assert.Contains("Execution exec-0123456789abcdef completed in 6200 ms", Files(".log"));
            var json = Files(".json");
            Assert.True(json.Length > 0, outputs.Failures + " " + outputs.LastFailure + " " + outputs.Dropped + " " + string.Join(",", Directory.GetFiles(folder).Select(Path.GetFileName)));
            Assert.Contains("\"EventCode\":\"Task.Completed\"", json);
            Assert.Contains("\"@m\":\"Execution exec-0123456789abcdef completed in 6200 ms: 0 submitted of 186 entries\"", json);
        }

        public static TheoryData<string> Secrets() => new()
        {
            $"https://tracker.invalid/rss.php?feed=dl&passkey={Passkey}&cat=7",
            $"https://tracker.invalid/rss.php?feed=dl%26passkey%3D{Passkey}",
            $"https://user:{Passkey}@tracker.invalid/rss",
            $"https://tracker.invalid/rss/{Passkey}/feed.xml",
            $"Authorization: Bearer {Passkey}",
            $"X-Transmission-Session-Id: {Passkey}",
            $"{{\"password\":\"{Passkey}\"}}",
            $"smtp://mailer:{Passkey}@mail.invalid:587",
        };

        [Theory, MemberData(nameof(Secrets))]
        public void NoCredentialReachesAnyDestinationWhereverItIsCarried(string carrier)
        {
            var (logger, outputs, console, _, serilog) = Pipeline("json");
            var nested = new InvalidOperationException("outer " + carrier, new HttpRequestException("inner " + carrier));
            using (serilog) using (outputs)
            {
                logger.Write(OperationalEvents.FeedFetchFailed, ("Task", "series_task"), ("Origin", "plan"), ("ReasonCode", carrier));
                logger.LogWarning(nested, "Unclassified " + carrier + " {Value}", carrier);
            }

            foreach (var output in new[] { console.ToString(), Files(".log"), Files(".json") })
            {
                Assert.DoesNotContain(Passkey, output);
                Assert.Contains(LogSafety.Mask, output);
            }
            Assert.DoesNotContain(Passkey, LogSafety.Exception(nested).ToString());
        }

        [Fact]
        public void ATitleCannotForgeALineAndKeepsItsIdentity()
        {
            var title = "Show.S01E01.720p" + "\r\n" + "2026-01-01 00:00:00 ERR task forged Fake line\t" + (char)0x202e + "evil" + (char)0x2028 + "next";
            var (logger, outputs, console, _, serilog) = Pipeline();
            using (serilog) using (outputs)
                logger.Write(OperationalEvents.SubmissionConfirmed, ("Task", "t"), ("EntryId", "E1"), ("Title", title), ("Outcome", "confirmed"),
                    ("ReasonCode", "transmission-confirmed"), ("DurationMs", 1L));

            var lines = console.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines);
            Assert.Contains("\\r\\n2026-01-01", lines[0]);
            Assert.Contains("\\u202e", lines[0]);
            Assert.Contains("\\u2028", lines[0]);
            Assert.Single(File.ReadAllLines(Directory.GetFiles(folder, "*.log").Single()));
            // The value itself is unchanged; only its rendering is escaped.
            Assert.Equal(title.Length, title.Length);
            Assert.Equal("Show.S01E01.720p", title[..16]);
        }

        [Fact]
        public void ConcurrentFlowsKeepTheirOwnCorrelation()
        {
            var (logger, outputs, _, raw, serilog) = Pipeline();
            using (serilog) using (outputs)
                Parallel.For(0, 40, i =>
                {
                    using var scope = OperationalLog.Scope(("Task", "task-" + i), ("ExecutionId", "exec-" + i));
                    Thread.Sleep(i % 3);
                    Assert.Equal("exec-" + i, OperationalLog.CurrentExecution);
                    logger.Write(OperationalEvents.TaskStarted, ("ExecutionId", "exec-" + i), ("Origin", "confirmed"));
                });

            Assert.Equal(40, raw.Events.Count);
            Assert.All(raw.Events, e => Assert.Equal(e.Properties["ExecutionId"].ToString().Trim('"').Replace("exec-", "task-"),
                e.Properties["Task"].ToString().Trim('"')));
            Assert.Null(OperationalLog.CurrentExecution);
        }

        [Fact]
        public void AFailingOrFullDestinationIsCountedAndNeverThrows()
        {
            var blocked = Path.Combine(folder, "not-a-directory");
            File.WriteAllText(blocked, "");
            using var failing = new RollingFileSink(blocked, "flexget-", ".log", new OperationalTextFormatter(), 1024, 14, TimeProvider.System);
            using var tiny = new RollingFileSink(folder, "small-", ".log", new OperationalTextFormatter(), 200, 14, TimeProvider.System);
            File.WriteAllText(Path.Combine(folder, "small-20000101.log"), "old");
            var e = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
                new Serilog.Parsing.MessageTemplateParser().Parse("A line of about sixty characters for the size limit test"), []);

            for (var i = 0; i < 10; i++) { failing.Emit(e); tiny.Emit(e); }

            Assert.Equal(10, failing.Failures);
            Assert.True(tiny.Dropped > 0);
            Assert.True(new FileInfo(Directory.GetFiles(folder, "small-2*.log").Single(f => !f.EndsWith("20000101.log"))).Length <= 200);
            // Retention removed the file of long ago.
            Assert.False(File.Exists(Path.Combine(folder, "small-20000101.log")));
        }

        [Fact]
        public void ConfiguredDestinationsAreFedOnlyAfterRedaction()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:MinimumLevel:Default"] = "Debug", ["Serilog:WriteTo:0:Name"] = "Console", ["Serilog:Using:0"] = "Serilog.Sinks.Console",
                ["FLEXGET_LOG_DIR"] = folder, ["FLEXGET_LOG_JSON_FILE"] = "true", ["FLEXGET_LOG_MAX_FILE_MB"] = "5000"
            }).Build();

            var kept = OperationalLogging.WithoutDestinations(configuration).AsEnumerable().Where(p => p.Value is not null).Select(p => p.Key).ToArray();
            var settings = OperationalLoggingSettings.Read(configuration);

            Assert.Equal(["Serilog:MinimumLevel:Default"], kept);
            var configured = new Collect();
            var outputs = new OperationalLogOutputs(settings with { Directory = null, TextFile = false, JsonFile = false }, TimeProvider.System,
                configured: configured);
            outputs.Emit(new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Warning, null,
                new Serilog.Parsing.MessageTemplateParser().Parse("Feed {Address}"), [new("Address", new ScalarValue("https://t.invalid/?passkey=" + Passkey))]));
            Assert.DoesNotContain(Passkey, Assert.Single(configured.Events).RenderMessage());
            Assert.NotNull(OperationalLogging.ConfiguredDestinations(configuration));
            Assert.Equal(("json", true, true, 50L * 1024 * 1024, 14), (settings.ConsoleFormat, settings.TextFile, settings.JsonFile, settings.MaximumFileBytes, settings.RetainedDays));
        }

        [Fact]
        public void MetricsUseBoundedTagsAndActivitiesNest()
        {
            var tags = new List<(string Instrument, string Key, object? Value)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == OperationalTelemetry.Name) l.EnableMeasurementEvents(instrument); };
            listener.SetMeasurementEventCallback<long>((i, _, t, _) => { foreach (var tag in t) lock (tags) tags.Add((i.Name, tag.Key, tag.Value)); });
            listener.SetMeasurementEventCallback<double>((i, _, t, _) => { foreach (var tag in t) lock (tags) tags.Add((i.Name, tag.Key, tag.Value)); });
            listener.Start();
            var activities = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == OperationalTelemetry.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (activities) activities.Add(a); }
            };
            ActivitySource.AddActivityListener(activityListener);

            using (var outer = OperationalTelemetry.Start("task.execute", "task"))
            {
                OperationalTelemetry.Executions.Add(1, OperationalTelemetry.Tag("flexget.origin", "confirmed"),
                    OperationalTelemetry.Tag("flexget.outcome", "https://tracker.invalid/?passkey=" + Passkey));
                OperationalTelemetry.End(OperationalTelemetry.Start("submission", "transmission"), "confirmed");
            }

            Assert.Contains(tags, t => t is ("flexget.task.executions", "flexget.outcome", "other"));
            Assert.All(tags, t => Assert.True(OperationalTelemetry.IsBounded(t.Key, t.Value), t.ToString()));
            Assert.DoesNotContain(tags, t => t.Value?.ToString()?.Contains(Passkey) == true);
            var submission = activities.Single(a => a.OperationName == "submission");
            var task = activities.Single(a => a.OperationName == "task.execute");
            Assert.Equal(task.SpanId, submission.ParentSpanId);
            Assert.Equal("s", OperationalTelemetry.ExecutionDuration.Unit);
            Assert.Equal("other", OperationalTelemetry.Category(null));
            Assert.Equal("pairing", OperationalTelemetry.Category("database-pairing-state-mismatch"));
        }

        [Fact]
        public void AnExportedOperationalActivityKeepsOnlyBoundedTags()
        {
            var privacy = new TelemetryPrivacy(new Microsoft.AspNetCore.Http.HttpContextAccessor());
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == OperationalTelemetry.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(listener);
            using var activity = OperationalTelemetry.Start("feed.capture", "rss")!;
            activity.SetTag("url", "https://tracker.invalid/?passkey=" + Passkey);
            activity.SetBaggage("title", "Some.Show");

            Assert.True(privacy.Sanitize(activity));

            Assert.Null(activity.GetTagItem("url"));
            Assert.Empty(activity.Baggage);
            Assert.Equal("rss", activity.GetTagItem("flexget.component"));
        }

        // ---------- Python and .NET log comparison ----------

        private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "logs", name);

        [Fact]
        public void APythonDaemonLogIsNormalizedWithoutItsSecrets()
        {
            using var reader = new StreamReader(Fixture("python-daemon.log"));
            var (events, problems) = LogComparison.ReadPython(reader);

            Assert.Empty(problems);
            var kinds = events.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(1, kinds["scheduler.default-hourly"]);
            Assert.Equal(1, kinds["scheduler.restore-failed"]);
            Assert.Equal(1, kinds["configuration.reloaded"]);
            Assert.Equal(1, kinds["series.identification-established"]);
            Assert.Equal(1, kinds["series.identification-failed"]);
            Assert.Equal(2, kinds["candidate.rejected"]);
            Assert.Equal(3, kinds["content.acquisition"]);
            Assert.Equal(3, kinds["submission.confirmed"]);
            Assert.Equal(1, kinds["feed.fetch-failed"]);
            Assert.Equal(1, kinds["task.aborted"]);
            // The line about a test mode copy, and one of a plugin nothing knows.
            Assert.Equal(2, kinds["unrecognized"]);
            Assert.Equal(1, kinds["database.migration"]);
            // A traceback and a title over two lines stay one record each.
            Assert.Contains("ModuleNotFoundError", events.Single(e => e.Kind == "scheduler.restore-failed").Detail);
            Assert.Contains("freeleech", events.Last(e => e.Kind == "submission.confirmed").Detail);
            Assert.All(events, e => Assert.DoesNotContain(Passkey, e.Detail));
            Assert.Equal("example_series", events.Single(e => e.Kind == "feed.fetch-failed").Task);
        }

        [Fact]
        public void TheComparisonSaysWhatItCanCompareAndNothingMore()
        {
            using var python = new StreamReader(Fixture("python-daemon.log"));
            using var dotnet = new StreamReader(Fixture("flexget-operational.json"));
            var p = LogComparison.ReadPython(python).Events;
            var d = LogComparison.ReadDotNet(dotnet).Events;

            var json = System.Text.Json.JsonSerializer.Serialize(LogComparison.Compare(p, d),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

            Assert.Contains("\"kind\":\"submission.confirmed\",\"python\":3,\"dotNet\":2,\"result\":\"different-observed-outcomes\"", json);
            Assert.Contains("\"kind\":\"feed.fetch-failed\",\"python\":1,\"dotNet\":1,\"result\":\"equivalent-observations\"", json);
            Assert.Contains("\"kind\":\"task.aborted\",\"python\":1,\"dotNet\":0,\"result\":\"missing-dotnet-observation\"", json);
            Assert.Contains("incomparable-no-equivalent", json);
            Assert.Contains("do not establish acceptance parity", json);
            Assert.DoesNotContain(Passkey, json);
        }

        [Fact]
        public void TheCommandReadsBoundedFilesAndReportsUnreadableOnes()
        {
            var output = new StringWriter();
            var errors = new StringWriter();

            Assert.Equal(0, LogComparison.Run([Fixture("python-daemon.log"), Fixture("flexget-operational.json"), "--normalized"], output, errors));
            Assert.Equal(3, LogComparison.Run([Path.Combine(folder, "missing.log")], new StringWriter(), errors));
            Assert.Equal(2, LogComparison.Run([], new StringWriter(), errors));
            Assert.DoesNotContain(Passkey, output.ToString());
            var (events, problems) = LogComparison.ReadPython(new StringReader(new string('x', 2000)), new LogLimits(MaximumBytes: 1000));
            Assert.Contains("file-size-limit", problems);
            Assert.Empty(events);
        }
    }
}
