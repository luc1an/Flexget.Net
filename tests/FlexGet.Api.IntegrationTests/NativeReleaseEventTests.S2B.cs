using System.Net;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

public sealed partial class NativeReleaseEventTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S2B_NativeExecutionCreatesNoParityStorageAndLeavesExistingStorageUntouched(bool existing)
    {
        var folder = Path.Combine(Path.GetTempPath(), "flexget-s2b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "parity.sqlite");
        try
        {
            if (existing)
            {
                using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE parity_schema(version INTEGER); INSERT INTO parity_schema VALUES(3); CREATE TABLE parity_results(value TEXT); INSERT INTO parity_results VALUES('historical-record')";
                command.ExecuteNonQuery();
            }
            var before = existing ? SHA256.HashData(File.ReadAllBytes(path)) : null;
            await using var h = await Installation(settings: new Dictionary<string, string>
            {
                // Old configuration must not revive the removed runtime infrastructure.
                ["FLEXGET_NATIVE_SHADOW_ENABLED"] = "true",
                ["FLEXGET_SHADOW_DB"] = path
            });
            var (status, report) = await InstallationTransition(h);
            Assert.True(status == HttpStatusCode.OK, report.GetRawText());
            await RemovePython(h);
            Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
            Assert.Null(typeof(Program).Assembly.GetType("FlexGet.Api.Shadow.ShadowQueue"));
            Assert.Null(typeof(Program).Assembly.GetType("FlexGet.Api.Shadow.ShadowService"));
            Assert.Null(typeof(Program).Assembly.GetType("FlexGet.Api.Shadow.ParityStore"));
            Assert.Equal(existing, File.Exists(path));
            if (existing) Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
            using var removed = await h.Client.GetAsync("/api/management/shadow");
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        }
        finally
        {
            // Only the two explicitly created private fixture paths are removed.
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task S2B_OperationalStoreDoesNotCreateShadowTablesOrChangeRetainedShadowRows()
    {
        using var fixture = new ApiFixture();
        var path = Path.Combine(fixture.DirectoryPath, "operations.sqlite");
        await using var h = await Harness.Start(settings: new() { ["FLEXGET_OPERATIONS_DB"] = path });
        Assert.False(File.Exists(path));
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE ops_shadow(value TEXT); INSERT INTO ops_shadow VALUES('historical-counts')";
            command.ExecuteNonQuery();
        }
        var before = SHA256.HashData(File.ReadAllBytes(path));
        await h.Restart();
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Null(typeof(Program).Assembly.GetType("FlexGet.Api.Operations.OperationalStore"));
    }
}
