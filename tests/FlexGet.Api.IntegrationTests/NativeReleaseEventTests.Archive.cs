using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlexGet.Api.Auth;
using FlexGet.Api.Import;
using FlexGet.Api.Recovery;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlexGet.Api.IntegrationTests
{
    /// <summary>Retiring a source generation, its archive, and stores that do not match (architecture §38.7, §38.9).</summary>
    public sealed partial class NativeReleaseEventTests
    {
        private static readonly string[] Archived = ["native_release_occurrence", "native_release_title", "native_history_ordering",
            "native_series_source", "native_episode_history", "native_season_history", "native_series", "native_series_authority"];

        /// <summary>A library with a title replaced under its id: its generation is contradicted.</summary>
        private static async Task<Harness> Contradicted()
        {
            var h = await Harness.Start(["Show", "Other"], releases: [(A, true), (B, false)]);
            h.Sql(h.Fixture.DatabasePath, "UPDATE episode_releases SET title='Show.S01E01.720p.HDTV.x264-ZZZ' WHERE id=1");
            _ = new LegacySeriesImporter(h.Store).Import(h.Owner, h.Fixture.DatabasePath);
            Grant(h);
            return h;
        }

        /// <summary>The rows of one owner as column and value, however they are stored.</summary>
        private static string[] OwnerRows(Harness h, string table, string owner)
        {
            using var db = new SqliteConnection($"Data Source={h.State};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} WHERE owner=@owner";
            command.Parameters.AddWithValue("@owner", owner);
            using var row = command.ExecuteReader();
            var rows = new List<string>();
            while (row.Read())
                rows.Add(JsonSerializer.Serialize(Enumerable.Range(0, row.FieldCount)
                    .ToDictionary(row.GetName, i => row.IsDBNull(i) ? null : row.GetValue(i))));
            return [.. rows.Order(StringComparer.Ordinal)];
        }

        private static async Task<JsonElement> Generations(Harness h) =>
            await h.Client.GetFromJsonAsync<JsonElement>("/api/management/recovery/generations");

        private static async Task<(HttpStatusCode Status, JsonElement Body)> ApplyDecision(Harness h, string id)
        {
            using var response = await h.Client.PostAsJsonAsync($"/api/management/recovery/dispositions/{id}/apply", new { });
            return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
        }

        private static RecoveryService Recovery(Harness h) => h.Factory.Services.GetRequiredService<RecoveryService>();

        [Fact]
        public async Task EveryRowAndColumnIsArchivedWithAVerifiableManifestAndOtherOwnersAreLeft()
        {
            await using var h = await Contradicted();
            foreach (var table in new[] { "native_series", "native_release_occurrence", "native_episode_history" })
            {
                var columns = string.Join(',', h.Rows(h.State, $"SELECT name FROM pragma_table_info('{table}') ORDER BY cid"));
                var other = columns.Replace("owner", "'another-owner'");
                if (columns.StartsWith("id,")) other = "'theirs-'||" + other;
                h.Sql(h.State, $"INSERT INTO {table} SELECT {other} FROM {table}");
            }
            var before = Archived.ToDictionary(table => table, table => OwnerRows(h, table, h.Owner));
            var theirs = Archived.ToDictionary(table => table, table => OwnerRows(h, table, "another-owner"));
            var conflict = await Conflict(h, "source-generation");
            var scope = conflict.GetProperty("evidence").GetProperty("scope");
            Assert.Equal(2, scope.GetProperty("ownerSeries").GetInt32());
            Assert.True(scope.GetProperty("reimportRequired").GetBoolean());
            Assert.False(scope.GetProperty("reversible").GetBoolean());
            Assert.StartsWith("sha256:", scope.GetProperty("proposedFingerprint").GetString());
            Assert.NotEmpty(scope.GetProperty("currentFingerprints").EnumerateArray());
            Assert.Equal(before.ToDictionary(p => p.Key, p => p.Value.Length),
                scope.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("rows").GetInt32()));
            var events = h.Stored();
            var aliases = h.Rows(h.State, "SELECT * FROM native_series_alias");
            var runs = h.Rows(h.State, "SELECT * FROM native_import_runs");

            var disposition = await Decide(h, "source-generation", "accept-new-generation");

            foreach (var (table, rows) in before)
                Assert.Equal(rows, h.Rows(h.State, $"SELECT body FROM native_archived_row WHERE owner='{h.Owner}' AND source_table='{table}'")
                    .Order(StringComparer.Ordinal));
            foreach (var (table, rows) in theirs) Assert.Equal(rows, OwnerRows(h, table, "another-owner"));
            Assert.Equal(events, h.Stored());
            Assert.Equal(aliases, h.Rows(h.State, "SELECT * FROM native_series_alias"));
            Assert.Equal(runs, h.Rows(h.State, "SELECT * FROM native_import_runs"));
            // The retired generation stays, with its contradiction.
            Assert.Single(h.Rows(h.State, "SELECT id FROM native_source_generation WHERE contradiction IS NOT NULL"));

            var files = h.Rows(h.State, "SELECT sequence,body FROM native_archived_row");
            var page = await Generations(h);
            var generation = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal("verified", generation.GetProperty("integrity").GetString());
            Assert.True(generation.GetProperty("matchesReview").GetBoolean());
            Assert.Equal(disposition.GetProperty("id").GetString(), generation.GetProperty("dispositionId").GetString());
            Assert.Equal(2, generation.GetProperty("affectedSeries").GetInt32());
            Assert.NotEmpty(generation.GetProperty("sourceFingerprints").EnumerateArray());
            Assert.Equal(before.ToDictionary(p => p.Key, p => p.Value.Length),
                generation.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("rows").GetInt32()));
            // Counts and digests only, and reading changes nothing.
            Assert.DoesNotContain("S01E01", page.ToString());
            Assert.Equal(files, h.Rows(h.State, "SELECT sequence,body FROM native_archived_row"));
            Assert.Empty(Recovery(h).Generations("another-owner", 1, 10, default).Items);

            // Repeating the retirement, and applying again, add nothing.
            Recovery(h).Apply(h.Owner, disposition.GetProperty("id").GetString()!);
            Assert.Equal(files, h.Rows(h.State, "SELECT sequence,body FROM native_archived_row"));

            // A changed archive is told.
            h.Sql(h.State, "DROP TRIGGER native_archived_row_no_update; UPDATE native_archived_row SET body=replace(body,'S01E01','S01E09') WHERE source_table='native_release_occurrence'");
            Assert.Equal("mismatch", (await Generations(h)).GetProperty("items")[0].GetProperty("integrity").GetString());
        }

        [Fact]
        public async Task TheArchiveIsOnlyForARecoveryOperator()
        {
            await using var h = await Contradicted();
            using (var anonymous = h.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
                Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/management/recovery/generations")).StatusCode);
            h.Factory.Services.GetRequiredService<IConfiguration>()[RecoveryOperators.Setting] = "[]";
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync("/api/management/recovery/generations")).StatusCode);
        }

        [Fact]
        public async Task ARetirementRequiresTheScopeThatWasReviewed()
        {
            await using var h = await Contradicted();
            var reviewed = await Conflict(h, "source-generation");
            // Another series of the owner changes, which the contradiction does not concern.
            h.Sql(h.State, "UPDATE native_series SET begin_identifier='S01E01' WHERE normalized_name='other'");

            Assert.Equal("recovery-evidence-stale", await Refused(h, Request(reviewed, "accept-new-generation")));
            Assert.Empty(h.Rows(h.State, "SELECT * FROM native_generation_retirement"));
        }

        [Theory]
        [InlineData("before-retirement-commit", false)]
        [InlineData("retired-before-applied", true)]
        public async Task AnInterruptedRetirementIsPendingUntilAnExplicitReplay(string stage, bool retired)
        {
            await using var h = await Contradicted();
            var old = h.Store.SourceGeneration(h.Owner)!.Id;
            var rows = h.Rows(h.State, "SELECT * FROM native_release_occurrence");
            Recovery(h).Observe = reached => { if (reached == stage) throw new IOException("stopped"); };

            var disposition = await Decide(h, "source-generation", "accept-new-generation");

            Assert.Equal("pending-projection", disposition.GetProperty("state").GetString());
            Assert.Equal(retired, h.Store.GenerationRetired(h.Owner, old));
            if (!retired)
            {
                Assert.Equal(rows, h.Rows(h.State, "SELECT * FROM native_release_occurrence"));
                Assert.Empty(h.Rows(h.State, "SELECT * FROM native_archived_row"));
            }
            await h.Restart();
            Grant(h);
            // Nothing completes it by itself.
            Assert.Equal(retired, h.Store.GenerationRetired(h.Owner, old));

            var (status, applied) = await ApplyDecision(h, disposition.GetProperty("id").GetString()!);

            Assert.Equal((HttpStatusCode.OK, "complete"), (status, applied.GetProperty("state").GetString()));
            Assert.True(h.Store.GenerationRetired(h.Owner, old));
            h.Import();
        }

        [Fact]
        public async Task APendingRetirementIsNeverMadeOnceRevokedOrOnceTheLibraryChanged()
        {
            await using var h = await Contradicted();
            Recovery(h).Observe = _ => throw new IOException("stopped");
            var first = (await Decide(h, "source-generation", "accept-new-generation")).GetProperty("id").GetString()!;
            Recovery(h).Observe = null;
            var conflict = await Conflict(h, "source-generation");

            var (status, revoked) = await Send(h, Request(conflict, "revoke", supersedes: first));
            Assert.Equal(HttpStatusCode.OK, status);
            // Applying the revocation retires nothing, and the revoked decision is not made.
            await ApplyDecision(h, revoked.GetProperty("id").GetString()!);
            var (refused, error) = await ApplyDecision(h, first);
            Assert.Equal((HttpStatusCode.Conflict, "recovery-disposition-replaced"), (refused, error.GetProperty("error").GetString()));
            Assert.Empty(h.Rows(h.State, "SELECT * FROM native_generation_retirement"));

            Recovery(h).Observe = _ => throw new IOException("stopped");
            var second = (await Decide(h, "source-generation", "accept-new-generation")).GetProperty("id").GetString()!;
            Recovery(h).Observe = null;
            h.Sql(h.State, "UPDATE native_series SET begin_identifier='S01E01' WHERE normalized_name='other'");

            var listed = (await h.Client.GetFromJsonAsync<JsonElement>("/api/management/recovery/dispositions")).GetProperty("items")[0];
            Assert.Equal("lapsed", listed.GetProperty("state").GetString());
            var (changed, code) = await ApplyDecision(h, second);
            Assert.Equal((HttpStatusCode.Conflict, "recovery-scope-changed"), (changed, code.GetProperty("error").GetString()));
            Assert.Empty(h.Rows(h.State, "SELECT * FROM native_generation_retirement"));
        }

        [Theory]
        [InlineData("state")]
        [InlineData("ledger")]
        public async Task StoresThatDoNotBelongTogetherBlockEverySeries(string restored)
        {
            await using var h = await Contradicted();
            var path = restored == "state" ? h.State : h.Ledger;
            var backup = path + ".backup";
            void Copy(string from, string to) => h.Sql(from, $"VACUUM INTO '{to.Replace("'", "''")}'");
            Copy(path, backup);
            await Decide(h, "source-generation", "accept-new-generation");
            h.Client.Dispose();
            h.Factory.Dispose();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm" }) File.Delete(path + suffix);
            File.Copy(backup, path, overwrite: true);
            await h.Restart();
            Grant(h);

            var type = restored == "state" ? "state-older-than-ledger" : "ledger-older-than-state";
            var conflict = (await Conflicts(h)).Single(c => c.GetProperty("type").GetString() == type);
            Assert.Empty(Options(conflict));
        }
    }
}
