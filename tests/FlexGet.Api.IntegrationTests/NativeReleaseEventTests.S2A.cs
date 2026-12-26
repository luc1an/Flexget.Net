using System.Net;
using System.Net.Http.Json;
using System.Text;
using FlexGet.Api.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests;

/// <summary>S2A: the S1D.1 observations corrected while removing per-series authority.</summary>
public sealed partial class NativeReleaseEventTests
{
    private static Dictionary<string, string> TestSettings(params (string Name, string Value)[] values) => values.ToDictionary(v => v.Name, v => v.Value);

    private static Dictionary<string, string> Uploads() => new()
    {
        ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
        ["FLEXGET_SOURCE_UPLOAD_DIR"] = Path.Combine(Path.GetTempPath(), "flexget-s2a-" + Guid.NewGuid().ToString("N"))
    };

    [Fact]
    public async Task S2A_FreshAndEmptyObsoleteTablesDoNotFabricateOutstandingAuthority()
    {
        await using var h = await Installation();
        Assert.Empty(h.Rows(h.Ledger, "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'authority_%'"));
        Assert.Null(Pairing(h).OutstandingSeriesAuthority());
        h.Sql(h.Ledger, "CREATE TABLE authority_records(owner TEXT,series_id TEXT,state TEXT); CREATE TABLE authority_pending(owner TEXT,series_id TEXT); CREATE TABLE authority_claims(name TEXT)");
        Assert.Null(Pairing(h).OutstandingSeriesAuthority());
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        Assert.Equal(3, h.Rows(h.Ledger, "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'authority_%'").Length);
    }

    [Fact]
    public async Task S2A_SuspendedInstallationDoesNotFetchAManualHttpTorrent()
    {
        await using var h = await Installation();
        h.History.RecordInstallationAuthority(ExecutionHistoryStore.ActivatingAuthority, "test", "{}");
        var acquired = h.Acquirer.Calls;
        using var response = await h.Client.PostAsJsonAsync("/api/execution/manual/inspect", new { url = "https://fixture.invalid/manual/Show.S01E02.720p.HDTV.x264-AAA" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(acquired, h.Acquirer.Calls);
        Assert.Empty(IntentRows(h));
    }

    [Theory]
    [InlineData("preparation")]
    [InlineData("suspended")]
    public async Task S2A_OldProtectedOrSuspendedAuthorityPreventsNativeActivation(string authority)
    {
        await using var h = await Installation();
        var series = h.Store.ResolveSeries(h.Owner, "Show")!.Id;
        h.Sql(h.Ledger, $"CREATE TABLE authority_records(owner TEXT,series_id TEXT,state TEXT); INSERT INTO authority_records VALUES('{h.Owner}','{series}','{authority}')");
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("series-authority-outstanding", Pairing(h).OutstandingSeriesAuthority());
        Assert.NotEqual("native", h.History.InstallationAuthority()?.Authority);
        Assert.Equal(authority, Assert.Single(h.Rows(h.Ledger, "SELECT state FROM authority_records")));
    }

    /// <summary>A: the configuration is read through the bound every evaluation uses.</summary>
    [Fact]
    public async Task S2A_AnOversizedConfigurationRefusesTheTransitionThroughTheBoundedReader()
    {
        await using var h = await Installation();
        File.AppendAllText(h.Fixture.YamlPath, "\n#" + new string('x', 1024 * 1024 + 10) + "\n");
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal((HttpStatusCode.Conflict, "transition-configuration-size-limit"), (status, Error(refused)));
        Assert.Equal("legacy", h.History.InstallationAuthority()!.Authority);
    }

    /// <summary>B: what the installation does not admit leaves no reservation and no intent.</summary>
    [Theory]
    [InlineData("suspended")]
    [InlineData("another-owner")]
    public async Task S2A_AnAcquisitionTheInstallationDoesNotAdmitReservesNothing(string state)
    {
        await using var h = await Installation();
        var plan = await PostOk(h, "/api/execution/manual/inspect", new { url = "https://fixture.invalid/manual/Show.S01E02.1080p.WEB-DL.x264-MAN.torrent" });
        if (state == "suspended") h.History.RecordInstallationAuthority(ExecutionHistoryStore.ActivatingAuthority, "test", "{}");
        else h.History.RecordInstallationAuthority(ExecutionHistoryStore.NativeAuthority, "test", "{}", "another-account", h.History.IntentWatermark());
        var manual = await PostOk(h, "/api/execution/manual/confirm", new { planId = plan.GetProperty("id").GetString(), confirm = true });
        Assert.Equal("blocked", manual.GetProperty("entries")[0].GetProperty("status").GetString());
        Assert.Equal("blocked", manual.GetProperty("status").GetString());
        Assert.Empty(IntentRows(h));
        Assert.Empty(h.Rows(h.Ledger, "SELECT identity FROM submission_reservations"));
        Assert.Equal(0, Adds(h));
    }

    [Fact]
    public async Task S2A_NativeConfigurationSaveDoesNotRequireTheFormerPythonLibrary()
    {
        await using var h = await Installation(settings: Uploads());
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        var yaml = File.ReadAllText(h.Fixture.YamlPath);
        await RemovePython(h);
        h.Factory.Services.GetRequiredService<IConfiguration>()["FLEXGET_LEGACY_DB"] = h.Fixture.DatabasePath;
        using var content = new StringContent(yaml, Encoding.UTF8, "text/plain");
        using var saved = await h.Client.PutAsync("/api/management/configuration", content);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
    }

    /// <summary>C: an uploaded pair that lost its library is not a configuration saved without one.</summary>
    [Fact]
    public async Task S2A_AnUploadedPairWhoseLibraryDisappearedIsNeverAFreshInstallation()
    {
        var settings = Uploads();
        await using var h = await Installation(settings: settings, import: false);
        using (var content = new StringContent(File.ReadAllText(h.Fixture.YamlPath), Encoding.UTF8, "text/plain"))
        using (var saved = await h.Client.PutAsync("/api/management/configuration", content))
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        // The pair was saved with the library; then the library is gone.
        var library = Directory.GetFiles(settings["FLEXGET_SOURCE_UPLOAD_DIR"], "db-config.sqlite", SearchOption.AllDirectories).Single();
        // While running (at a restart the pair already fails its startup validation, closed).
        File.Delete(library);
        var (status, refused) = await InstallationTransition(h);
        Assert.Equal((HttpStatusCode.Conflict, "transition-python-library-unavailable"), (status, Error(refused)));
        Assert.Equal("legacy", h.History.InstallationAuthority()!.Authority);
    }

    /// <summary>D: the transition counts series with the attribution native execution uses.</summary>
    [Fact]
    public async Task S2A_TheTransitionReportCountsSeriesAsNativeExecutionDoes()
    {
        await using var h = await Installation();
        // A movie added by hand before the transition withholds no series natively.
        var movie = await Manual(h, "Fixture.Movie.2020.1080p.BluRay.x264", "Movie");
        Assert.Equal("submitted", movie.GetProperty("entries")[0].GetProperty("status").GetString());
        var (status, report) = await InstallationTransition(h);
        Assert.True(status == HttpStatusCode.OK, report.GetRawText());
        Assert.Empty(report.GetProperty("withheld").EnumerateArray());
        Assert.Equal(report.GetProperty("series").GetProperty("total").GetInt32(), report.GetProperty("series").GetProperty("executable").GetInt32());
        await RemovePython(h);
        Assert.Equal("submitted", Status(await RunTask(h, "fixture_task", [Second]), Second));
    }
}
