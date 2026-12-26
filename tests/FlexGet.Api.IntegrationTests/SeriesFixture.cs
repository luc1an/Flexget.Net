using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace FlexGet.Api.IntegrationTests
{
    internal static class SeriesFixture
    {
        public static ApiFixture Create(int count = 125, Action<SqliteConnection>? customize = null)
        {
            var fixture = new ApiFixture();
            var seed = Path.Combine(fixture.DirectoryPath, "series-seed.sqlite");
            using (var db = new SqliteConnection($"Data Source={seed};Pooling=False"))
            {
                db.Open();
                using var schema = db.CreateCommand();
                // Columns match the inspected offline legacy schema, including unused columns.
                schema.CommandText = """
                    CREATE TABLE series (id INTEGER PRIMARY KEY, name VARCHAR, name_lower VARCHAR,
                        identified_by VARCHAR, begin_episode_id INTEGER);
                    CREATE TABLE series_tasks (id INTEGER PRIMARY KEY, series_id INTEGER, name VARCHAR);
                    CREATE TABLE series_alternate_names (id INTEGER PRIMARY KEY, series_id INTEGER,
                        alt_name VARCHAR, alt_name_normalized VARCHAR);
                    """;
                schema.ExecuteNonQuery();
                for (var index = 1; index <= count; index++)
                {
                    using var insert = db.CreateCommand();
                    insert.CommandText = "INSERT INTO series (id,name,name_lower) VALUES (@id,@name,@lower)";
                    insert.Parameters.AddWithValue("@id", index);
                    insert.Parameters.AddWithValue("@name", $"Show {index:000}");
                    insert.Parameters.AddWithValue("@lower", $"show {index:000}");
                    insert.ExecuteNonQuery();
                    if (index % 2 == 1)
                    {
                        using var task = db.CreateCommand();
                        task.CommandText = "INSERT INTO series_tasks(series_id,name) VALUES (@id,'fixture_task')";
                        task.Parameters.AddWithValue("@id", index);
                        task.ExecuteNonQuery();
                    }
                }
                customize?.Invoke(db);
            }
            File.Copy(seed, fixture.DatabasePath, overwrite: true);
            return fixture;
        }

        public static SeriesReader Reader(ApiFixture fixture) => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_LEGACY_DB"] = fixture.DatabasePath }).Build());

        public static void Execute(SqliteConnection db, string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }
}
