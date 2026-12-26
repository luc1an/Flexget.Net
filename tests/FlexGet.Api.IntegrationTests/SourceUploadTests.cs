using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlexGet.Api.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    public sealed class SourceUploadTests
    {
        private static MultipartFormDataContent Pair(byte[] database, string yaml = "tasks: {uploaded_task: {rss: 'https://fixture.invalid/redacted'}}", bool confirmed = true)
        {
            var body = new MultipartFormDataContent();
            body.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(yaml)), "configuration", "../../PRIVATE-config.yml");
            body.Add(new ByteArrayContent(database), "database", "../../PRIVATE-db.sqlite");
            if (confirmed) body.Add(new StringContent("true"), "sanitized"); return body;
        }
        private static async Task Csrf(HttpClient client)
        {
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            var value = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", value.GetProperty("token").GetString());
        }
        private static byte[] Database(ApiFixture fixture)
        {
            var path = Path.Combine(fixture.DirectoryPath, "upload-test.sqlite"); File.Copy(fixture.DatabasePath, path);
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            { db.Open(); using var c = db.CreateCommand(); c.CommandText = "UPDATE series SET name='Uploaded Show',name_lower='uploaded show'"; c.ExecuteNonQuery(); }
            return File.ReadAllBytes(path);
        }
        [Fact]
        public async Task HostModeDisablesUploadsAndAnonymousRequestsAreDenied()
        {
            using var fixture = new ApiFixture(); using var factory = fixture.CreateFactory(); using var anonymous = factory.CreateHttpsClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management/sources")).StatusCode);
            using var body = Pair(File.ReadAllBytes(fixture.DatabasePath));
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/management/sources", body)).StatusCode);
            using var client = await SeriesEndpointTests.Login(factory); await Csrf(client);
            Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/management/sources")).GetProperty("uploadEnabled").GetBoolean());
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/management/sources", body)).StatusCode);
        }
        [Fact]
        public async Task PairActivatesImmediatelyPersistsAcrossRestartAndNeverChangesMountedFiles()
        {
            using var fixture = new ApiFixture(); var before = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
            var yamlBefore = File.ReadAllText(fixture.YamlPath); var database = Database(fixture);
            using (var factory = new ApiFactory(fixture, ApiFixture.Password, true))
            using (var client = await SeriesEndpointTests.Login(factory))
            {
                await Csrf(client); using var body = Pair(database);
                var response = await client.PostAsync("/api/management/sources", body);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(new[] { "uploaded_task" }, await client.GetFromJsonAsync<string[]>("/api/tasks"));
                Assert.Contains("Uploaded Show", await client.GetStringAsync("/api/series?in_config=all"));
                Assert.Equal("uploaded", (await client.GetFromJsonAsync<JsonElement>("/api/management/sources")).GetProperty("activeSource").GetString());
                using var bad = Pair(database, "tasks: [PRIVATE_YAML_SECRET");
                var rejected = await client.PostAsync("/api/management/sources", bad);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
                var error = await rejected.Content.ReadAsStringAsync(); Assert.DoesNotContain("PRIVATE_YAML_SECRET", error); Assert.DoesNotContain(fixture.DirectoryPath, error);
                Assert.Equal(new[] { "uploaded_task" }, await client.GetFromJsonAsync<string[]>("/api/tasks"));
                using var replacement = Pair(database, "tasks: {replacement: {seen: false}}");
                Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/management/sources", replacement)).StatusCode);
                Assert.Single(Directory.GetDirectories(Path.Combine(fixture.DirectoryPath, "imports")));
                var stored = Directory.GetDirectories(Path.Combine(fixture.DirectoryPath, "imports")).Single();
                Assert.Equal(SHA256.HashData(database), SHA256.HashData(File.ReadAllBytes(Path.Combine(stored, "db-config.sqlite"))));
                if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(stored, "config.yml")));
            }
            using (var factory = new ApiFactory(fixture, ApiFixture.Password, true))
            using (var client = await SeriesEndpointTests.Login(factory))
            { Assert.Equal(new[] { "replacement" }, await client.GetFromJsonAsync<string[]>("/api/tasks")); Assert.Contains("Uploaded Show", await client.GetStringAsync("/api/series?in_config=all")); }
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath))); Assert.Equal(yamlBefore, File.ReadAllText(fixture.YamlPath));
            Assert.False(File.Exists(Path.Combine(fixture.DirectoryPath, "PRIVATE-config.yml")));
        }
        [Theory]
        [InlineData("csrf")]
        [InlineData("confirmation")]
        [InlineData("sqlite")]
        [InlineData("wal")]
        [InlineData("size")]
        [InlineData("extra")]
        public async Task UnsafeRequestsLeaveSourcesMounted(string failure)
        {
            using var fixture = new ApiFixture(); using var factory = new ApiFactory(fixture, ApiFixture.Password, true); using var client = await SeriesEndpointTests.Login(factory);
            var database = Database(fixture); if (failure == "sqlite") database = new byte[100];
            if (failure == "wal") { database[18] = 2; database[19] = 2; }
            if (failure != "csrf") await Csrf(client);
            using var body = Pair(database, failure == "size" ? new string('x', 1048577) : "tasks: {}", failure != "confirmation");
            if (failure == "extra") body.Add(new StringContent("PRIVATE"), "unexpected");
            var response = await client.PostAsync("/api/management/sources", body);
            Assert.Equal(failure is "sqlite" or "wal" ? HttpStatusCode.UnprocessableEntity : failure == "size" ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("mounted", (await client.GetFromJsonAsync<JsonElement>("/api/management/sources")).GetProperty("activeSource").GetString());
            Assert.Equal(new[] { "fixture_task" }, await client.GetFromJsonAsync<string[]>("/api/tasks"));
        }
        [Fact]
        public void StorageRefusesUnownedDirectoriesTraversalAndSymlinks()
        {
            using var fixture = new ApiFixture(); var root = Path.Combine(fixture.DirectoryPath, "store"); Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "original"), "untouched");
            fixture.Provision();
            IConfiguration Config(string path) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DOTNET_RUNNING_IN_CONTAINER"] = "true", ["FLEXGET_SOURCE_UPLOAD_DIR"] = path }).Build();
            Assert.ThrowsAny<InvalidOperationException>(() => new ImportedSources(Config(root), fixture.SourceIdentity));
            Assert.ThrowsAny<InvalidOperationException>(() => new ImportedSources(Config(Path.Combine(root, "..", "other")), fixture.SourceIdentity));
            var link = Path.Combine(fixture.DirectoryPath, "link");
            try { Directory.CreateSymbolicLink(link, root); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }
            try { Assert.ThrowsAny<InvalidOperationException>(() => new ImportedSources(Config(link), fixture.SourceIdentity)); }
            finally { Directory.Delete(link); }
        }
        [Fact]
        public async Task LimitsCancellationSingleReceiverAndTrailingSeparatorAreSafe()
        {
            using var fixture = new ApiFixture(); var root = Path.Combine(fixture.DirectoryPath, "store");
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
                ["FLEXGET_SOURCE_UPLOAD_DIR"] = root + Path.DirectorySeparatorChar,
                ["FLEXGET_CONFIG_PATH"] = fixture.YamlPath,
                ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath
            }).Build();
            var sources = fixture.ManagedSources(settings);
            using (sources.TryReceive()) Assert.Null(sources.TryReceive());
            using var yamlStream = new MemoryStream(Encoding.UTF8.GetBytes("tasks: {}")); using var databaseStream = new MemoryStream(Database(fixture));
            var yaml = new FormFile(yamlStream, 0, yamlStream.Length, "configuration", "ignored");
            var tooLarge = new FormFile(databaseStream, 0, ImportedSources.MaxDatabaseBytes + 1, "database", "ignored");
            await Assert.ThrowsAsync<InvalidDataException>(() => sources.Import(yaml, tooLarge, default));
            var database = new FormFile(databaseStream, 0, databaseStream.Length, "database", "ignored");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sources.Import(yaml, database, new(true)));
            Assert.Equal("mounted", sources.ActiveSource);
            Assert.Equal(0, await sources.Import(yaml, database, default));
            Assert.Equal("uploaded", sources.ActiveSource);
            Assert.Single(Directory.GetDirectories(root));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(root));
        }
        [Theory]
        [InlineData("/api/management/sources/")]
        [InlineData("/API/Management/Sources")]
        public async Task RouteVariantsCannotBypassHeaderOnlyCsrf(string route)
        {
            using var fixture = new ApiFixture(); using var factory = new ApiFactory(fixture, ApiFixture.Password, true); using var client = await SeriesEndpointTests.Login(factory);
            var token = (await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf")).GetProperty("token").GetString();
            using var body = Pair(Database(fixture)); body.Add(new StringContent(token!), "__RequestVerificationToken");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(route, body)).StatusCode);
            Assert.Equal("mounted", (await client.GetFromJsonAsync<JsonElement>("/api/management/sources")).GetProperty("activeSource").GetString());
        }
        [Fact]
        public void CorruptActivationMetadataNeverSilentlyFallsBackToMountedFiles()
        {
            using var fixture = new ApiFixture(); var root = Path.Combine(fixture.DirectoryPath, "store");
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
                ["FLEXGET_SOURCE_UPLOAD_DIR"] = root
            }).Build();
            _ = fixture.ManagedSources(settings);
            var pointer = Path.Combine(root, "active"); File.WriteAllText(pointer, "../../PRIVATE_PATH");
            var error = Assert.ThrowsAny<InvalidOperationException>(() => fixture.ManagedSources(settings));
            Assert.DoesNotContain("PRIVATE_PATH", error.ToString());
            File.Delete(pointer); Directory.CreateDirectory(pointer);
            Assert.ThrowsAny<InvalidOperationException>(() => fixture.ManagedSources(settings));
        }
    }
}
