using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Import;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>
    /// The operator import and its reports, through the real endpoints and the real
    /// authentication and authorization, over disposable legacy, native, ledger and
    /// authentication databases. A test account is an operator only when a test lists its id.
    /// </summary>
    public sealed class SeriesImportApiTests
    {
        private const string Route = "/api/management/series-import";
        private const string Second = "second-account";
        private const string Setting = "FLEXGET_SERIES_IMPORT_OPERATOR_IDS";
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        // Alpha: release 1 downloaded, 2 its proper, not downloaded, 3 another episode.
        // Beta: release 4, downloaded. Titles carry a marker that must never be returned.
        private const string Library = """
            INSERT INTO series VALUES(1,'Alpha','alpha','ep',NULL),(2,'Beta','beta','ep',NULL);
            INSERT INTO series_tasks VALUES(1,1,'tv'),(2,2,'tv');
            INSERT INTO series_episodes VALUES(1,'S01E01',1,1,'ep',1),(2,'S01E02',1,2,'ep',1),(3,'S01E01',1,1,'ep',2);
            INSERT INTO episode_releases VALUES
                (1,1,'720p hdtv h264',0,1,'Alpha.S01E01.TITLE-MARKER','2020'),
                (2,1,'720p hdtv h264',1,0,'Alpha.S01E01.PROPER.TITLE-MARKER','2020'),
                (3,2,'720p hdtv h264',0,1,'Alpha.S01E02.TITLE-MARKER','2020'),
                (4,3,'720p hdtv h264',0,1,'Beta.S01E01.TITLE-MARKER','2020');
            """;

        private const string Appended = "INSERT INTO episode_releases VALUES(5,2,'720p hdtv h264',1,1,'Alpha.S01E02.PROPER.TITLE-MARKER','2021')";

        private static void WriteLibrary(string path, string rows)
        {
            File.Delete(path);
            Sql(path, """
                CREATE TABLE series(id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR, identified_by VARCHAR, begin_episode_id INTEGER);
                CREATE TABLE series_alternate_names(id INTEGER PRIMARY KEY, alt_name VARCHAR, alt_name_normalized VARCHAR, series_id INTEGER);
                CREATE TABLE series_tasks(id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                CREATE TABLE series_episodes(id INTEGER PRIMARY KEY, identifier VARCHAR, season INTEGER, number INTEGER, identified_by VARCHAR, series_id INTEGER);
                CREATE TABLE episode_releases(id INTEGER PRIMARY KEY, episode_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                CREATE TABLE series_seasons(id INTEGER PRIMARY KEY, identifier VARCHAR, identified_by VARCHAR, season INTEGER, series_id INTEGER);
                CREATE TABLE season_releases(id INTEGER PRIMARY KEY, season_id INTEGER, quality VARCHAR, proper_count INTEGER, downloaded BOOLEAN, title VARCHAR, first_seen DATETIME);
                """ + rows);
        }

        private static void Sql(string path, string sql)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static string[] Rows(string path, string table)
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT * FROM " + table;
            using var row = command.ExecuteReader();
            var rows = new List<string>();
            while (row.Read()) rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
            return [.. rows.Order(StringComparer.Ordinal)];
        }

        private sealed class Harness : IAsyncDisposable
        {
            public ApiFixture Fixture { get; }
            public WebApplicationFactory<Program> Factory { get; private set; } = null!;
            public HttpClient Client { get; private set; } = null!;
            private readonly bool uploads;
            private readonly Action<IServiceCollection>? services;
            /// <summary>The accounts whose ids the harness lists as operators.</summary>
            private readonly HashSet<string> operators = new(StringComparer.Ordinal) { "fixture-admin" };
            private bool grant = true;
            private string? startupSetting;

            private Harness(ApiFixture fixture, bool uploads, Action<IServiceCollection>? services)
            {
                Fixture = fixture;
                this.uploads = uploads;
                this.services = services;
            }

            /// <param name="grant">Whether the bootstrap account is listed as an operator.</param>
            public static async Task<Harness> Start(string? rows = Library, bool uploads = false,
                Action<IServiceCollection>? services = null, ApiFixture? fixture = null, bool grant = true,
                string? startupSetting = null)
            {
                var harness = new Harness(fixture ?? new ApiFixture(), uploads, services)
                { grant = grant && startupSetting is null, startupSetting = startupSetting };
                if (rows is not null) WriteLibrary(harness.Fixture.DatabasePath, rows);
                await harness.Boot();
                return harness;
            }

            private async Task Boot()
            {
                WebApplicationFactory<Program> factory = new ApiFactory(Fixture, ApiFixture.Password, uploads);
                if (services is not null) factory = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services));
                if (startupSetting is not null)
                    factory = factory.WithWebHostBuilder(builder => builder.UseSetting(Setting, startupSetting));
                Factory = factory;
                Client = await SeriesEndpointTests.Login(Factory);
                await RssSimulationTests.Token(Client);
                if (grant) await Grant();
            }

            /// <summary>Sets the operator setting of the running application.</summary>
            public void Configure(string? value) => Factory.Services.GetRequiredService<IConfiguration>()[Setting] = value;

            private async Task Grant()
            {
                var ids = new List<string>();
                foreach (var name in operators) ids.Add(await UserId(name));
                Configure(JsonSerializer.Serialize(ids));
            }

            /// <summary>Restarts with the operator setting given at startup, as a deployment would.</summary>
            public async Task RestartWith(string setting)
            {
                grant = false;
                startupSetting = setting;
                await Restart();
            }

            public async Task Restart()
            {
                Client.Dispose();
                Factory.Dispose();
                await Boot();
            }

            public string State => Path.Combine(Fixture.DirectoryPath, "state.sqlite");
            public string Ledger => Path.Combine(Fixture.DirectoryPath, "executions.sqlite");
            public SeriesImportService Service => Factory.Services.GetRequiredService<SeriesImportService>();
            public NativeStateStore Store => Factory.Services.GetRequiredService<NativeStateStore>();
            public void Legacy(string sql) => Sql(Fixture.DatabasePath, sql);

            public async Task<string> UserId(string name = "fixture-admin")
            {
                using var scope = Factory.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
                return (await users.FindByNameAsync(name))!.Id;
            }

            /// <summary>Another signed in account, an operator only when asked.</summary>
            public async Task<HttpClient> Account(string name = Second, bool isOperator = false)
            {
                using (var scope = Factory.Services.CreateScope())
                {
                    var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
                    Assert.True((await users.CreateAsync(new IdentityUser { UserName = name }, ApiFixture.Password)).Succeeded);
                }
                if (isOperator)
                {
                    operators.Add(name);
                    await Grant();
                }
                var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
                await RssSimulationTests.Token(client);
                using var login = await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = ApiFixture.Password });
                login.EnsureSuccessStatusCode();
                await RssSimulationTests.Token(client);
                return client;
            }

            public async Task<(HttpStatusCode Status, JsonElement Body)> Post(object? body = null, HttpClient? client = null,
                string query = "", CancellationToken cancellation = default)
            {
                using var response = await (client ?? Client).PostAsJsonAsync(Route + query, body ?? new { confirm = true }, cancellation);
                return (response.StatusCode, await Json(response));
            }

            public async Task<JsonElement> Import(HttpStatusCode expected = HttpStatusCode.OK, string state = "completed")
            {
                var (status, body) = await Post();
                Assert.True(expected == status, body.ToString());
                var import = body.GetProperty("import");
                Assert.Equal(state, import.GetProperty("state").GetString());
                Assert.Equal(state == "completed", import.GetProperty("complete").GetBoolean());
                Assert.True(body.GetProperty("recorded").GetBoolean());
                return import;
            }

            public async Task<JsonElement> Get(string path = "", HttpClient? client = null, HttpStatusCode expected = HttpStatusCode.OK)
            {
                using var response = await (client ?? Client).GetAsync(Route + path);
                var body = await Json(response);
                Assert.True(expected == response.StatusCode, body.ToString());
                return body;
            }

            private async Task<JsonElement> Json(HttpResponseMessage response)
            {
                var text = await response.Content.ReadAsStringAsync();
                // Nothing the endpoints return may carry a title, a path or a connection.
                Assert.DoesNotContain("TITLE-MARKER", text);
                Assert.DoesNotContain("flexget-api-test-", text);
                Assert.DoesNotContain("Data Source", text);
                return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
            }

            public async Task<JsonElement> Series(string name, bool compare = false, HttpClient? client = null)
            {
                var page = await Get("/series?perPage=100&compare=" + (compare ? "true" : "false"), client);
                var item = page.GetProperty("items").EnumerateArray().Single(series => series.GetProperty("name").GetString() == name);
                Assert.False(item.TryGetProperty("nativeAuthority", out var removedAuthority));
                Assert.Equal("not-provable", item.GetProperty("matchesLivePython").GetString());
                return item;
            }

            public async ValueTask DisposeAsync()
            {
                Client.Dispose();
                Factory.Dispose();
                await Task.CompletedTask;
                Fixture.Dispose();
            }
        }

        private static string? Text(JsonElement element, params string[] path)
        {
            foreach (var name in path) element = element.GetProperty(name);
            return element.ValueKind == JsonValueKind.Null ? null : element.ToString();
        }

        private static string? Refusal(JsonElement series) => Text(series, "source", "refusal");
        private static (string?, string?) Comparison(JsonElement series) => (Text(series, "comparison", "state"), Text(series, "comparison", "reason"));

        /// <summary>Holds the import of one owner at a stage until released.</summary>
        private sealed class Gate : IDisposable
        {
            private readonly ManualResetEventSlim release = new();
            private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Reached => reached.Task.WaitAsync(Patience);
            public void Release() => release.Set();

            public Gate(SeriesImportService service, string owner, LegacyImportStage stage = LegacyImportStage.SeriesAcquiring) =>
                service.Observe = (importing, at, _) =>
                {
                    if (importing != owner || at != stage || reached.Task.IsCompleted) return;
                    reached.SetResult();
                    Assert.True(release.Wait(Patience));
                };

            public void Dispose() => release.Set();
        }

        // ---------- Authorization ----------

        [Theory]
        [InlineData("POST", "")]
        [InlineData("GET", "")]
        [InlineData("GET", "/runs")]
        [InlineData("GET", "/series")]
        [InlineData("GET", "/series?compare=true")]
        [InlineData("GET", "/series/S0")]
        public async Task UnauthenticatedRequestsAreRejectedBeforeAnythingHappens(string method, string path)
        {
            await using var h = await Harness.Start();
            using var anonymous = h.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            await RssSimulationTests.Token(anonymous);

            using var request = new HttpRequestMessage(new HttpMethod(method), Route + path)
            { Content = method == "POST" ? JsonContent.Create(new { confirm = true }) : null };
            using var response = await anonymous.SendAsync(request);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("never-imported", Text(await h.Get(), "state"));
        }

        private static readonly (string Method, string Path)[] Routes =
        [
            ("POST", ""), ("GET", ""), ("GET", "/runs"), ("GET", "/series"), ("GET", "/series?compare=true"), ("GET", "/series/S0")
        ];

        private static async Task<HttpStatusCode> Status(HttpClient client, string method, string path)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), Route + path)
            { Content = method == "POST" ? JsonContent.Create(new { confirm = true }) : null };
            using var response = await client.SendAsync(request).WaitAsync(Patience);
            return response.StatusCode;
        }

        /// <summary>Every route refuses the account, and nothing was recorded or imported.</summary>
        private static async Task Forbidden(Harness h, HttpClient client)
        {
            var imports = 0;
            h.Service.Observe = (_, _, _) => imports++;
            foreach (var (method, path) in Routes)
                Assert.Equal((method, path, HttpStatusCode.Forbidden), (method, path, await Status(client, method, path)));
            Assert.Equal(0, imports);
            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
            // The native store may not even have been created yet.
            if (File.Exists(h.State))
            {
                Assert.Empty(Rows(h.State, "native_import_runs"));
                Assert.Empty(Rows(h.State, "native_series"));
            }
        }

        [Theory]
        [InlineData("POST", "")]
        [InlineData("GET", "")]
        [InlineData("GET", "/runs")]
        [InlineData("GET", "/series")]
        [InlineData("GET", "/series?compare=true")]
        [InlineData("GET", "/series/S0")]
        public async Task AnAccountThatIsNotAnOperatorIsForbidden(string method, string path)
        {
            await using var h = await Harness.Start();
            using var ordinary = await h.Account();

            Assert.Equal(HttpStatusCode.Forbidden, await Status(ordinary, method, path));

            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
            Assert.Equal("never-imported", Text(await h.Get(), "state"));
            Assert.Empty(Rows(h.State, "native_import_runs"));
        }

        [Fact]
        public async Task ASecondAccountGainsNothingFromTheOperatorsImport()
        {
            await using var h = await Harness.Start();
            await h.Import();
            var runs = Rows(h.State, "native_import_runs");
            var audit = Rows(h.Ledger, "series_import_audit");
            var alpha = Text(await h.Series("Alpha"), "id");
            using var ordinary = await h.Account();

            foreach (var (method, path) in Routes.Append(("GET", "/series/" + alpha)))
                Assert.Equal(HttpStatusCode.Forbidden, await Status(ordinary, method, path));
            // Nothing in a request makes an account an operator.
            using var claiming = await ordinary.PostAsJsonAsync(Route + "?" + Setting + "=%5B%22x%22%5D",
                new { confirm = true, FLEXGET_SERIES_IMPORT_OPERATOR_IDS = new[] { await h.UserId(Second) } });

            Assert.Equal(HttpStatusCode.Forbidden, claiming.StatusCode);
            Assert.Equal(runs, Rows(h.State, "native_import_runs"));
            Assert.Equal(audit, Rows(h.Ledger, "series_import_audit"));
            // Other endpoints are as they were.
            foreach (var path in new[] { "/api/tasks", "/api/management/status", "/api/management/history", "/api/auth/me" })
                Assert.Equal(HttpStatusCode.OK, (await ordinary.GetAsync(path)).StatusCode);
        }

        /// <summary>The refusal needs no antiforgery token, and an operator still does.</summary>
        [Fact]
        public async Task WithoutAnAntiforgeryTokenAnOrdinaryAccountIsStillForbidden()
        {
            await using var h = await Harness.Start();
            using var ordinary = await h.Account();
            ordinary.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");

            Assert.Equal(HttpStatusCode.Forbidden, await Status(ordinary, "POST", ""));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("[]")]
        public async Task WithoutAListedOperatorEverybodyIsForbidden(string? value)
        {
            await using var h = await Harness.Start(grant: false);
            h.Configure(value);

            await Forbidden(h, h.Client);
        }

        /// <summary>The id of the account is in the value; anything wrong beside it voids the value.</summary>
        [Theory]
        [InlineData("ID")]
        [InlineData("ID,other")]
        [InlineData("\"ID\"")]
        [InlineData("{\"ID\":true}")]
        [InlineData("[\"ID\",]")]
        [InlineData("[\"ID\"")]
        [InlineData("[\"ID\",5]")]
        [InlineData("[\"ID\",null]")]
        [InlineData("[\"ID\",\"\"]")]
        [InlineData("[\"ID\",\"  \"]")]
        [InlineData("[\"ID\",\"*\"]")]
        [InlineData("[\"*\"]")]
        [InlineData("[\"ID*\"]")]
        [InlineData("[\"ID\",\"a?\"]")]
        [InlineData("[\"ID other\"]")]
        [InlineData("[\"ID\",[\"x\"]]")]
        [InlineData("[\"ID\",\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\",\"8\",\"9\",\"10\",\"11\",\"12\",\"13\",\"14\",\"15\",\"16\"]")]
        public async Task AMalformedSettingAuthorizesNobody(string value)
        {
            await using var h = await Harness.Start(grant: false);
            h.Configure(value.Replace("ID", await h.UserId()));

            await Forbidden(h, h.Client);
        }

        [Fact]
        public async Task OnlyTheExactIdIsAnOperator()
        {
            await using var h = await Harness.Start(grant: false);
            var id = await h.UserId();
            Assert.NotEqual(id, id.ToUpperInvariant());
            foreach (var other in new[] { "unknown-id", id.ToUpperInvariant(), id[..^1], id[1..], id + "0", "0" + id, "fixture-admin" })
            {
                h.Configure(JsonSerializer.Serialize(new[] { other }));
                await Forbidden(h, h.Client);
            }

            // Surrounding whitespace is the one thing forgiven, and other ids may be listed.
            h.Configure(JsonSerializer.Serialize(new[] { "unknown-id", "  " + id + "\t" }));

            await h.Import();
        }

        [Fact]
        public async Task AUsernameThatEqualsAListedIdGrantsNothing()
        {
            await using var h = await Harness.Start(grant: false);
            using var impostor = await h.Account("listed-operator-id");
            h.Configure("[\"listed-operator-id\"]");

            await Forbidden(h, impostor);
            await Forbidden(h, h.Client);
        }

        [Fact]
        public async Task ALockedOrRemovedAccountLosesItsPermission()
        {
            await using var h = await Harness.Start();
            using var second = await h.Account(isOperator: true);
            await h.Get(client: second);
            using var scope = h.Factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            var user = (await users.FindByNameAsync(Second))!;

            // The session of the account is still valid.
            Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, await Status(second, "GET", ""));
            Assert.True((await users.SetLockoutEndDateAsync(user, null)).Succeeded);
            Assert.Equal(HttpStatusCode.OK, await Status(second, "GET", ""));
            Assert.True((await users.DeleteAsync(user)).Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, await Status(second, "POST", ""));
            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
        }

        /// <summary>What a deployment does: read the own id, set it, restart.</summary>
        [Fact]
        public async Task TheBootstrapAccountBecomesAnOperatorByItsOwnId()
        {
            await using var h = await Harness.Start(grant: false);
            await Forbidden(h, h.Client);
            using var anonymous = h.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/auth/me")).StatusCode);

            var me = await h.Client.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var id = me.GetProperty("id").GetString()!;
            Assert.Equal((await h.UserId(), "fixture-admin"), (id, me.GetProperty("username").GetString()));
            await h.RestartWith(JsonSerializer.Serialize(new[] { id }));

            var import = await h.Import();
            Assert.Equal(id, Text(import, "operator"));
            await h.Get();
            await h.Get("/runs");
            var alpha = await h.Series("Alpha", compare: true);
            await h.Get("/series/" + Text(alpha, "id") + "?compare=true");
            // An account created afterwards is not one.
            using var later = await h.Account();
            Assert.Equal(HttpStatusCode.Forbidden, await Status(later, "GET", ""));
        }

        [Fact]
        public async Task AnInvalidSettingDoesNotStopTheApplication()
        {
            await using var h = await Harness.Start(startupSetting: "not-json");

            Assert.Equal(HttpStatusCode.OK, (await h.Client.GetAsync("/api/health")).StatusCode);
            await Forbidden(h, h.Client);
        }

        /// <summary>
        /// While another thread holds the source for writing, anything that asks for a source
        /// lease waits. A refused request does not wait; an operator's comparison does.
        /// </summary>
        [Fact]
        public async Task AForbiddenRequestAcquiresNoSourceLease()
        {
            await using var h = await Harness.Start();
            using var ordinary = await h.Account();
            var sources = h.Factory.Services.GetRequiredService<ImportedSources>();
            var gate = (ReaderWriterLockSlim)typeof(ImportedSources)
                .GetField("gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sources)!;
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var writer = new Thread(() =>
            {
                gate.EnterWriteLock();
                held.Set();
                release.Wait(Patience);
                gate.ExitWriteLock();
            });
            writer.Start();
            Assert.True(held.Wait(Patience));
            Task<HttpStatusCode> waiting;
            try
            {
                foreach (var (method, path) in Routes)
                    Assert.Equal(HttpStatusCode.Forbidden, await Status(ordinary, method, path));
                waiting = Status(h.Client, "GET", "/series?compare=true");
                await Task.Delay(500);
                Assert.False(waiting.IsCompleted);
            }
            finally
            {
                release.Set();
                writer.Join();
            }
            Assert.Equal(HttpStatusCode.OK, await waiting);
        }

        [Fact]
        public async Task AnImportWithoutTheAntiforgeryTokenIsRejected()
        {
            await using var h = await Harness.Start();
            h.Client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");

            using var response = await h.Client.PostAsJsonAsync(Route, new { confirm = true });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
        }

        [Theory]
        [InlineData("""{"confirm":true,"path":"C:\\other.sqlite"}""", "", "series-import-input-invalid")]
        [InlineData("""{"confirm":true,"databasePath":"/etc/passwd"}""", "", "series-import-input-invalid")]
        [InlineData("""{"confirm":true,"owner":"someone-else"}""", "", "series-import-input-invalid")]
        [InlineData("""{"confirm":true}""", "?owner=someone-else", "series-import-input-invalid")]
        [InlineData("""{"confirm":true}""", "?path=other.sqlite", "series-import-input-invalid")]
        [InlineData("""{}""", "", "series-import-input-invalid")]
        [InlineData("""{"confirm":false}""", "", "series-import-confirmation-required")]
        public async Task NoCallerCanNameASourceOrAnOwner(string body, string query, string error)
        {
            await using var h = await Harness.Start();

            using var response = await h.Client.PostAsync(Route + query, new StringContent(body, Encoding.UTF8, "application/json"));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(error, Text(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement, "error"));
            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
            Assert.Empty(Rows(h.State, "native_series"));
        }

        [Theory]
        [InlineData("?owner=x")]
        [InlineData("/runs?owner=x")]
        [InlineData("/runs?page=0")]
        [InlineData("/runs?perPage=-1")]
        [InlineData("/series?page=abc")]
        [InlineData("/series?compare=yes")]
        [InlineData("/series?compare=true&path=x")]
        [InlineData("/series/S0?owner=x")]
        public async Task ReportsRefuseUnknownAndInvalidParameters(string path)
        {
            await using var h = await Harness.Start();

            Assert.Equal("series-import-input-invalid", Text(await h.Get(path, expected: HttpStatusCode.BadRequest), "error"));
        }

        [Fact]
        public async Task EveryReportAndRunIsScopedToItsOwner()
        {
            await using var h = await Harness.Start();
            await h.Import();
            var alpha = Text(await h.Series("Alpha"), "id")!;
            using var other = await h.Account(isOperator: true);

            Assert.Equal("never-imported", Text(await h.Get(client: other), "state"));
            Assert.Equal("0", Text(await h.Get(client: other), "series", "total"));
            Assert.Null(Text(await h.Get(client: other), "generation"));
            Assert.Equal("0", Text(await h.Get("/runs", other), "total"));
            Assert.Empty((await h.Get("/series?compare=true", other)).GetProperty("items").EnumerateArray());
            Assert.Equal("series-import-series-not-found",
                Text(await h.Get("/series/" + alpha, other, HttpStatusCode.NotFound), "error"));

            // The second account imports the same installation source into its own state.
            var (status, body) = await h.Post(client: other);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(await h.UserId(Second), Text(body, "import", "operator"));
            Assert.NotEqual(alpha, Text(await h.Series("Alpha", client: other), "id"));
            Assert.Equal("1", Text(await h.Get("/runs"), "total"));
            Assert.Equal("1", Text(await h.Get("/runs", other), "total"));
        }

        // ---------- Import behavior ----------

        [Fact]
        public async Task NothingImportsWithoutAnExplicitRequest()
        {
            await using var h = await Harness.Start();
            await h.Restart();

            var status = await h.Get();

            Assert.Equal(("never-imported", "False", "0"), (Text(status, "state"), Text(status, "active"), Text(status, "series", "total")));
            Assert.False(status.TryGetProperty("nativeAuthority", out var removedAuthority));
            Assert.Empty(Rows(h.State, "native_import_runs"));
            Assert.Empty(Rows(h.Ledger, "series_import_audit"));
        }

        [Fact]
        public async Task AnAuthorizedImportIsAuditedAndNeverWritesTheSource()
        {
            await using var h = await Harness.Start();
            var before = SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath));
            var user = await h.UserId();

            var import = await h.Import();

            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath)));
            Assert.Equal((user, "mounted", "completed"), (Text(import, "operator"), Text(import, "sourceKind"), Text(import, "runStatus")));
            Assert.Equal("sha256:" + Convert.ToHexStringLower(before), Text(import, "sourceFingerprint"));
            Assert.Equal(("2", "2", "0"), (Text(import, "summary", "series", "total"), Text(import, "summary", "series", "completed"),
                Text(import, "summary", "series", "unsupported")));
            Assert.Equal("4", Text(import, "summary", "releasesRead"));
            Assert.NotNull(Text(import, "finishedAt"));
            var status = await h.Get();
            Assert.Equal(Text(import, "requestId"), Text(status, "latest", "requestId"));
            Assert.Equal((Text(import, "generationId"), "initial", (string?)null),
                (Text(status, "generation", "id"), Text(status, "generation", "basis"), Text(status, "generation", "contradiction")));
            Assert.Equal(("2", "2"), (Text(status, "series", "total"), Text(status, "series", "complete")));

            var alpha = await h.Series("Alpha");
            Assert.Equal(("complete", "True"), (Text(alpha, "history", "state"), Text(alpha, "history", "complete")));
            Assert.Equal(("ordered", "True"), (Text(alpha, "ordering", "status"), Text(alpha, "ordering", "readable")));
            Assert.Equal(("True", (string?)null, "established", "True"), (Text(alpha, "source", "available"), Refusal(alpha),
                Text(alpha, "source", "continuity"), Text(alpha, "source", "titlesComplete")));
            Assert.Equal((64, "1", "3", "3"), (Text(alpha, "source", "digest")!.Length, Text(alpha, "source", "digestFormat"),
                Text(alpha, "storedReleaseOccurrences"), Text(alpha, "source", "titledReleases")));
            Assert.Equal((Text(import, "runId"), Text(import, "sourceFingerprint")),
                (Text(alpha, "lastVerifiedRun", "runId"), Text(alpha, "lastVerifiedRun", "sourceFingerprint")));
            // Nothing was compared, so nothing is claimed to match.
            Assert.Equal(("unknown", "not-compared"), Comparison(alpha));
            var one = await h.Get("/series/" + Text(alpha, "id"));
            Assert.Equal(alpha.ToString(), one.GetProperty("series").ToString());
            Assert.Equal("not-compared", Text(one, "currentSource", "state"));
        }

        [Fact]
        public async Task ReimportsKeepUnchangedEvidenceAndFollowAChangedSource()
        {
            await using var h = await Harness.Start();
            var first = await h.Import();
            var digest = Text(await h.Series("Alpha"), "source", "digest");

            var second = await h.Import();

            Assert.NotEqual(Text(first, "requestId"), Text(second, "requestId"));
            Assert.Equal((Text(first, "generationId"), "0"), (Text(second, "generationId"), Text(second, "summary", "episodeRowsWritten")));
            Assert.Equal(digest, Text(await h.Series("Alpha"), "source", "digest"));

            h.Legacy(Appended);
            var third = await h.Import();

            Assert.NotEqual(Text(second, "sourceFingerprint"), Text(third, "sourceFingerprint"));
            var alpha = await h.Series("Alpha", compare: true);
            Assert.NotEqual(digest, Text(alpha, "source", "digest"));
            Assert.Equal(("matching", null), Comparison(alpha));
            Assert.Equal("3", Text(await h.Get("/runs"), "total"));
            var page = await h.Get("/runs?page=2&perPage=2");
            Assert.Equal(Text(first, "requestId"), Text(page.GetProperty("items")[0], "requestId"));
        }

        [Fact]
        public async Task AnUnsupportedSeriesMakesTheImportPartialAndSaysSo()
        {
            await using var h = await Harness.Start(Library + "UPDATE series SET identified_by='date' WHERE id=2");

            var import = await h.Import(state: "partial");

            Assert.Equal(("1", "1", "1"), (Text(import, "summary", "series", "completed"), Text(import, "summary", "series", "incomplete"),
                Text(import, "summary", "series", "unsupported")));
            Assert.Contains(import.GetProperty("summary").GetProperty("codes").EnumerateArray(),
                code => Text(code, "code")!.StartsWith("unsupported", StringComparison.Ordinal));
            var beta = await h.Series("Beta", compare: true);
            Assert.Equal(("False", "False", "history-not-complete"),
                (Text(beta, "history", "complete"), Text(beta, "ordering", "readable"), Refusal(beta)));
            Assert.Null(Text(beta, "lastVerifiedRun"));
            Assert.Null(Text(beta, "source", "digest"));
            Assert.Equal(("unknown", "recorded-evidence-unavailable"), Comparison(beta));
            Assert.Null(Refusal(await h.Series("Alpha")));
        }

        [Fact]
        public async Task ASeriesIdentityConflictIsReportedAndNotMerged()
        {
            await using var h = await Harness.Start(Library +
                "INSERT INTO series_alternate_names VALUES(1,'Same','same',1),(2,'Same','same',2)");

            var (status, body) = await h.Post();

            Assert.Equal(HttpStatusCode.OK, status);
            var import = body.GetProperty("import");
            Assert.Equal(("partial", "False", "2"), (Text(import, "state"), Text(import, "complete"), Text(import, "summary", "series", "conflicted")));
            Assert.Contains(import.GetProperty("summary").GetProperty("codes").EnumerateArray(),
                code => Text(code, "code") == "ambiguous-series-name");
        }

        [Fact]
        public async Task AGenerationContradictionWithholdsEvidenceAndIsReported()
        {
            await using var h = await Harness.Start();
            await h.Import();
            h.Legacy("UPDATE episode_releases SET title='other.TITLE-MARKER' WHERE id=2");

            var import = await h.Import(state: "partial");

            Assert.Contains(import.GetProperty("summary").GetProperty("codes").EnumerateArray(),
                code => Text(code, "code") == "source-release-id-reused");
            Assert.Equal("source-release-id-reused", Text(await h.Get(), "generation", "contradiction"));
            var beta = await h.Series("Beta", compare: true);
            Assert.Equal(("source-generation-contradicted", "source-release-id-reused"), (Refusal(beta), Text(beta, "source", "contradiction")));
            Assert.Equal(("unknown", "recorded-evidence-unavailable"), Comparison(beta));
            Assert.Equal("True", Text(beta, "ordering", "readable"));
            var alpha = await h.Series("Alpha");
            Assert.Equal(("conflicted", "release-title-changed"), (Text(alpha, "history", "state"), Text(alpha, "source", "continuityReason")));
        }

        [Fact]
        public async Task AnUnverifiedAdoptionIsReported()
        {
            await using var h = await Harness.Start();
            await h.Import();
            Sql(h.State, "DROP TABLE native_generation_retirement; DROP TABLE native_archived_row; DROP TABLE native_release_event; DROP TABLE native_event_checkpoint; DROP TABLE native_source_generation; DROP TABLE native_release_title; DROP TABLE native_series_source;" +
                "UPDATE native_schema_meta SET version=4");
            h.Legacy("UPDATE series_tasks SET name='other' WHERE id=2");
            await h.Restart();

            await h.Import();

            Assert.Equal("adopted-changed-source", Text(await h.Get(), "generation", "basis"));
            var alpha = await h.Series("Alpha", compare: true);
            Assert.Equal(("source-adoption-unverified", "True"), (Refusal(alpha), Text(alpha, "ordering", "readable")));
            Assert.Equal(("unknown", "recorded-evidence-unavailable"), Comparison(alpha));
        }

        [Fact]
        public async Task ARetainedOccurrenceIsReported()
        {
            await using var h = await Harness.Start();
            await h.Import();
            h.Legacy("DELETE FROM episode_releases WHERE id=2");

            await h.Import();

            var alpha = await h.Series("Alpha", compare: true);
            Assert.Equal(("retained-occurrence-not-in-source", "retained-occurrence-not-in-source", "3"),
                (Refusal(alpha), Text(alpha, "source", "continuityReason"), Text(alpha, "storedReleaseOccurrences")));
            Assert.Equal(("complete", "True"), (Text(alpha, "history", "state"), Text(alpha, "ordering", "readable")));
        }

        [Theory]
        [InlineData("missing", HttpStatusCode.ServiceUnavailable, "source-unavailable")]
        [InlineData("not-sqlite", HttpStatusCode.UnprocessableEntity, "source-rejected")]
        public async Task AnUnusableSourceImportsNothingAndIsAudited(string damage, HttpStatusCode status, string state)
        {
            await using var h = await Harness.Start();
            await h.Import();
            var history = Rows(h.State, "native_episode_history");
            var series = Rows(h.State, "native_series");
            if (damage == "missing") File.Delete(h.Fixture.DatabasePath);
            else File.WriteAllText(h.Fixture.DatabasePath, new string('x', 200));

            await h.Import(status, state);

            Assert.Equal(history, Rows(h.State, "native_episode_history"));
            Assert.Equal(series, Rows(h.State, "native_series"));
            Assert.Equal(state, Text(await h.Get(), "state"));
            var alpha = await h.Series("Alpha", compare: true);
            Assert.Equal(("unavailable", "source-unavailable"), Comparison(alpha));
            // The stored evidence is still what it was, and is not called current.
            Assert.Null(Refusal(alpha));
        }

        [Fact]
        public async Task ASourceModifiedDuringTheImportIsRefused()
        {
            await using var h = await Harness.Start();
            var owner = await h.UserId();
            h.Service.Observe = (_, stage, _) => { if (stage == LegacyImportStage.Verifying) h.Legacy(Appended); };

            var import = await h.Import(HttpStatusCode.UnprocessableEntity, "source-rejected");

            Assert.Contains(import.GetProperty("summary").GetProperty("codes").EnumerateArray(), code => Text(code, "code") == "source-changed");
            Assert.Equal("0", Text(await h.Get(), "series", "complete"));
            Assert.Equal("history-not-complete", Refusal(await h.Series("Alpha")));
        }

        // ---------- Cancellation ----------

        [Theory]
        [InlineData("Extracted", 0)]
        [InlineData("SeriesAcquiring", 0)]
        [InlineData("RecordWritten", 1)]
        [InlineData("Verifying", 2)]
        public async Task ACancelledImportIsRecordedAndNeverComplete(string at, int minimumSeries)
        {
            await using var h = await Harness.Start();
            var owner = await h.UserId();
            using var cancellation = new CancellationTokenSource();
            h.Service.Observe = (_, stage, _) => { if (stage.ToString() == at) cancellation.Cancel(); };

            var result = h.Service.Import(owner, cancellation.Token);

            Assert.Equal(("cancelled", false, true), (result.Import.State, result.Import.Complete, result.Recorded));
            // Cancelled while the source was read: there is no run at all.
            Assert.Equal(at == "Extracted", result.Import.RunId is null);
            Assert.NotNull(result.Import.FinishedAt);
            await h.Restart();
            var status = await h.Get();
            Assert.Equal(("cancelled", "False", "0"), (Text(status, "state"), Text(status, "active"), Text(status, "series", "complete")));
            Assert.True(int.Parse(Text(status, "series", "total")!) >= minimumSeries);
            Assert.DoesNotContain(Rows(h.State, "native_import_runs"), row => row.Contains("|completed|"));

            await h.Import();
            Assert.Equal("2", Text(await h.Get(), "series", "complete"));
        }

        [Fact]
        public async Task ACancelledHttpRequestStopsTheImportAndRecordsIt()
        {
            await using var h = await Harness.Start();
            var owner = await h.UserId();
            using var gate = new Gate(h.Service, owner);
            using var cancellation = new CancellationTokenSource();

            var request = h.Post(cancellation: cancellation.Token);
            await gate.Reached;
            cancellation.Cancel();
            // The test server ends the client's task only after the handler has returned, so
            // the held import is released while that task is still pending.
            await Task.Delay(500);
            gate.Release();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

            var status = await h.Get();
            for (var i = 0; i < 300 && Text(status, "active") == "True"; i++)
            {
                await Task.Delay(50);
                status = await h.Get();
            }
            Assert.Equal(("cancelled", "0"), (Text(status, "state"), Text(status, "series", "complete")));
        }

        // ---------- Concurrency ----------

        [Fact]
        public async Task ASecondImportOfAnOwnerIsRefusedWhileOneRuns()
        {
            await using var h = await Harness.Start();
            using var gate = new Gate(h.Service, await h.UserId());
            var first = h.Post();
            await gate.Reached;

            var (status, body) = await h.Post();

            Assert.Equal((HttpStatusCode.Conflict, "series-import-busy"), (status, Text(body, "error")));
            var running = await h.Get();
            Assert.Equal(("True", "active", "running"), (Text(running, "active"), Text(running, "state"), Text(running, "latest", "runStatus")));
            Assert.Equal("1", Text(await h.Get("/runs"), "total"));
            gate.Release();
            Assert.Equal(HttpStatusCode.OK, (await first).Status);
            await h.Import();
        }

        [Fact]
        public async Task AnotherOwnerImportsWhileOneImportRuns()
        {
            await using var h = await Harness.Start();
            using var other = await h.Account(isOperator: true);
            using var gate = new Gate(h.Service, await h.UserId());
            var first = h.Post();
            await gate.Reached;

            var (status, body) = await h.Post(client: other).WaitAsync(Patience);

            Assert.Equal((HttpStatusCode.OK, "completed"), (status, Text(body, "import", "state")));
            Assert.Equal("False", Text(await h.Get(client: other), "active"));
            gate.Release();
            Assert.Equal(HttpStatusCode.OK, (await first).Status);
        }

        private static MultipartFormDataContent Pair(string databasePath)
        {
            var body = new MultipartFormDataContent();
            body.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("tasks: {uploaded: {rss: 'https://fixture.invalid/redacted'}}")), "configuration", "config.yml");
            body.Add(new ByteArrayContent(File.ReadAllBytes(databasePath)), "database", "db.sqlite");
            body.Add(new StringContent("true"), "sanitized");
            return body;
        }

        [Fact]
        public async Task AnUploadWaitsForARunningImportAndReadersDoNot()
        {
            await using var h = await Harness.Start(uploads: true);
            var upload = Path.Combine(h.Fixture.DirectoryPath, "upload.sqlite");
            WriteLibrary(upload, Library + Appended);
            var mounted = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(h.Fixture.DatabasePath)));
            var uploaded = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(upload)));
            using var gate = new Gate(h.Service, await h.UserId());
            var import = h.Post();
            await gate.Reached;

            using var body = Pair(upload);
            var replacing = h.Client.PostAsync("/api/management/sources", body);
            await Task.Delay(500);

            Assert.False(replacing.IsCompleted);
            // Waiting for the source must not make everyone else wait as well.
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(new[] { "fixture_task" }, await h.Client.GetFromJsonAsync<string[]>("/api/tasks").WaitAsync(TimeSpan.FromSeconds(10)));
                // A comparison takes a source lease of its own.
                var compared = await h.Get("/series?compare=true").WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal("read", Text(compared, "currentSource", "state"));
            }
            gate.Release();
            var (status, result) = await import;
            Assert.Equal((HttpStatusCode.OK, "completed", "mounted", mounted),
                (status, Text(result, "import", "state"), Text(result, "import", "sourceKind"), Text(result, "import", "sourceFingerprint")));
            using var activated = await replacing.WaitAsync(Patience);
            Assert.Equal(HttpStatusCode.OK, activated.StatusCode);

            // The next request sees the new source and says the recorded evidence is behind it.
            var alpha = await h.Series("Alpha", compare: true);
            Assert.Equal(("changed", "series-digest-differs"), Comparison(alpha));
            Assert.Equal("False", Text(alpha, "comparison", "fileUnchanged"));
            var next = await h.Import();
            Assert.Equal(("uploaded", uploaded), (Text(next, "sourceKind"), Text(next, "sourceFingerprint")));
            Assert.Equal(("matching", null), Comparison(await h.Series("Alpha", compare: true)));
        }

        private sealed class Feed : IConfiguredRssFetcher
        {
            public byte[] Fetch(Uri uri, string? username, string? password, CancellationToken cancellation) =>
                Encoding.UTF8.GetBytes("<rss version='2.0'><channel><title>Fixture</title><item><title>Show S01E02 720p</title>" +
                    $"<link>magnet:?xt=urn:btih:{new string('a', 40)}</link></item></channel></rss>");
        }

        private sealed class Acquirer : ITorrentAcquirer
        {
            public ITorrentPayload Acquire(string url, CancellationToken cancellation) => TorrentMetainfo.Magnet(url);
        }

        [Fact]
        public async Task SimulationAndExecutionAreTheSameBeforeDuringAndAfterAnImport()
        {
            await using var rpc = await ControlledExecutionTests.Rpc.Start();
            var fixture = new ApiFixture();
            RssSimulationTests.Seed(fixture, "ALTER TABLE series_seasons ADD COLUMN season INTEGER;" +
                "INSERT INTO series_episodes VALUES(1,1,'S01E01',1,1,'ep'); INSERT INTO episode_releases VALUES(1,1,'720p',0,1);");
            File.WriteAllText(fixture.YamlPath, RssSimulationTests.Configuration.Replace(
                "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN'", "rss: 'https://fixture.invalid/PRIVATE_FEED_TOKEN', transmission: true"));
            await using var h = await Harness.Start(rows: null, fixture: fixture, services: services =>
            {
                services.RemoveAll<IConfiguredRssFetcher>(); services.AddSingleton<IConfiguredRssFetcher>(new Feed());
                services.RemoveAll<ITorrentAcquirer>(); services.AddSingleton<ITorrentAcquirer>(new Acquirer());
                services.RemoveAll<ITransmissionClient>(); services.AddSingleton(rpc.Client);
            });
            var settings = h.Factory.Services.GetRequiredService<IConfiguration>();
            settings["FLEXGET_TRANSMISSION_ENABLED"] = "true";
            settings["FLEXGET_TRANSMISSION_RPC_URL"] = "http://127.0.0.1:9091/transmission/rpc";

            async Task<JsonElement> Send(string path, object body)
            {
                using var response = await h.Client.PostAsJsonAsync(path, body);
                var text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, text);
                return JsonDocument.Parse(text).RootElement.Clone();
            }
            async Task<string> Simulate() => (await Send("/api/simulation/run",
                new { task = "fixture_task", rssXml = "", fetchConfiguredRss = true })).GetProperty("entries").ToString();
            var before = await Simulate();

            using var gate = new Gate(h.Service, await h.UserId());
            var import = h.Post();
            await gate.Reached;
            var during = await Simulate();
            var plan = await Send("/api/execution/plan", new { task = "fixture_task" });
            var result = await Send("/api/execution/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
            gate.Release();

            Assert.Equal((HttpStatusCode.OK, "completed"), ((await import).Status, Text((await import).Body, "import", "state")));
            Assert.Equal(before, during);
            Assert.Equal("submitted", Text(result.GetProperty("entries")[0], "status"));
            Assert.Equal(1, rpc.Adds);
            // The handoff protects the episode exactly as it did before there was any import.
            var again = await Send("/api/execution/plan", new { task = "fixture_task" });
            Assert.Equal("filtered-out", Text(again.GetProperty("entries")[0], "status"));
            Assert.Single(Rows(h.Ledger, "submission_intents"));
        }

        // ---------- Restart ----------

        /// <summary>
        /// The databases as they are at a point of a running import are what a process that
        /// died there leaves behind.
        /// </summary>
        [Theory]
        [InlineData("SeriesAcquiring", 1, "running", 0)]
        [InlineData("RecordWritten", 1, "running", 0)]
        [InlineData("Verifying", 1, "running", 0)]
        [InlineData("Publishing", 1, "completed", 0)]
        [InlineData("Publishing", 2, "completed", 1)]
        public async Task ARestartDuringAnImportReportsItInterruptedAndResumesNothing(string at, int occurrence,
            string runStatus, int complete)
        {
            await using var h = await Harness.Start();
            var died = new ApiFixture();
            var seen = 0;
            h.Service.Observe = (_, stage, _) =>
            {
                if (stage.ToString() != at || ++seen != occurrence) return;
                foreach (var name in new[] { "auth.sqlite", "state.sqlite", "executions.sqlite" })
                {
                    using var from = new SqliteConnection($"Data Source={Path.Combine(h.Fixture.DirectoryPath, name)};Pooling=False");
                    using var to = new SqliteConnection($"Data Source={Path.Combine(died.DirectoryPath, name)};Pooling=False");
                    from.Open();
                    to.Open();
                    from.BackupDatabase(to);
                }
            };
            await h.Import();
            Assert.Equal(occurrence, Math.Min(seen, occurrence));
            // The identity belongs to the databases that were copied.
            Directory.CreateDirectory(Path.GetDirectoryName(died.IdentityPath)!);
            File.Copy(h.Fixture.IdentityPath, died.IdentityPath);

            await using var restarted = await Harness.Start(fixture: died);
            var status = await restarted.Get();

            Assert.Equal(("False", "interrupted", "False"), (Text(status, "active"), Text(status, "state"), Text(status, "latest", "complete")));
            Assert.Equal((runStatus, (string?)null), (Text(status, "latest", "runStatus"), Text(status, "latest", "finishedAt")));
            Assert.Equal(complete.ToString(), Text(status, "series", "complete"));
            var runs = Rows(restarted.State, "native_import_runs");
            await restarted.Restart();
            Assert.Equal(runs, Rows(restarted.State, "native_import_runs"));

            await restarted.Import();
            Assert.Equal("2", Text(await restarted.Get(), "series", "complete"));
            var history = await restarted.Get("/runs");
            Assert.Equal(["completed", "interrupted"], history.GetProperty("items").EnumerateArray().Select(item => Text(item, "state")));
        }

        [Fact]
        public async Task AuditAndReportsSurviveARestart()
        {
            await using var h = await Harness.Start();
            await h.Import();
            h.Legacy("DELETE FROM episode_releases WHERE id=2");
            await h.Import();
            File.WriteAllText(h.Fixture.DatabasePath, new string('x', 200));
            await h.Import(HttpStatusCode.UnprocessableEntity, "source-rejected");
            var runs = (await h.Get("/runs")).ToString();
            var series = (await h.Get("/series")).ToString();
            var status = (await h.Get()).ToString();

            await h.Restart();

            Assert.Equal(runs, (await h.Get("/runs")).ToString());
            Assert.Equal(series, (await h.Get("/series")).ToString());
            Assert.Equal(status, (await h.Get()).ToString());
        }

        // ---------- Audit boundary ----------

        private sealed class FaultyAudit(ISeriesImportAudit inner, string fail) : ISeriesImportAudit
        {
            private void Fail(string step) { if (fail == step) throw new IOException("injected PRIVATE path"); }
            public void BeginSeriesImport(string requestId, string owner, string operatorId, string sourceKind, DateTimeOffset requested)
            { Fail("begin"); inner.BeginSeriesImport(requestId, owner, operatorId, sourceKind, requested); }
            public void AttributeSeriesImport(string requestId, string owner, string runId, string? sourceFingerprint)
            { Fail("attribute"); inner.AttributeSeriesImport(requestId, owner, runId, sourceFingerprint); }
            public void FinishSeriesImport(string requestId, string owner, string outcome, string? generationId, string? summary, DateTimeOffset finished)
            { Fail("finish"); inner.FinishSeriesImport(requestId, owner, outcome, generationId, summary, finished); }
            public (SeriesImportAudit[] Items, int Total) SeriesImports(string owner, int page, int perPage) => inner.SeriesImports(owner, page, perPage);
        }

        [Theory]
        [InlineData("begin")]
        [InlineData("attribute")]
        [InlineData("finish")]
        public async Task AnAuditThatCannotBeWrittenNeverLeavesAnUnattributedImport(string fail)
        {
            await using var h = await Harness.Start(services: services =>
            {
                services.RemoveAll<ISeriesImportAudit>();
                services.AddSingleton<ISeriesImportAudit>(provider =>
                    new FaultyAudit((ISeriesImportAudit)provider.GetRequiredService<IExecutionHistoryStore>(), fail));
            });

            var (status, body) = await h.Post();

            Assert.DoesNotContain("PRIVATE", body.ToString());
            if (fail == "begin")
            {
                Assert.Equal((HttpStatusCode.ServiceUnavailable, "series-import-unavailable"), (status, Text(body, "error")));
                Assert.Empty(Rows(h.State, "native_import_runs"));
                return;
            }
            if (fail == "attribute")
            {
                Assert.Equal((HttpStatusCode.ServiceUnavailable, "persistence-failed"), (status, Text(body, "import", "state")));
                Assert.Empty(Rows(h.State, "native_series"));
                Assert.Contains("|failed|", Assert.Single(Rows(h.State, "native_import_runs")));
                return;
            }
            // The import happened and is linked to its request, whose end is unknown.
            Assert.Equal((HttpStatusCode.OK, "completed", "False"), (status, Text(body, "import", "state"), Text(body, "recorded")));
            var stored = await h.Get();
            Assert.Equal(("interrupted", Text(body, "import", "runId"), "completed"),
                (Text(stored, "state"), Text(stored, "latest", "runId"), Text(stored, "latest", "runStatus")));
        }

        [Fact]
        public async Task AFinishedAuditRecordIsNeverRewrittenAndAnUnknownAuditSchemaIsRefused()
        {
            await using var h = await Harness.Start();
            await h.Import();
            Assert.Throws<SqliteException>(() => Sql(h.Ledger, "UPDATE series_import_audit SET outcome='partial'"));
            h.Client.Dispose();
            h.Factory.Dispose();

            Sql(h.Ledger, "UPDATE series_import_audit_schema SET version=2");
            var settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_EXECUTION_DB"] = h.Ledger }).Build();

            Assert.Throws<InvalidDataException>(() => { _ = new ExecutionHistoryStore(settings); });
        }
    }
}
