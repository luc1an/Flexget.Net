using FlexGet.Configuration;
using FlexGet.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace FlexGet.CompatibilityTests
{
    public sealed class CompatibilitySmokeTests
    {
        [Fact]
        public void YamlReaderPreservesUnknownPluginNames()
        {
            using var reader = new StringReader("tasks:\n  series_feed:\n    transmission: true\n    custom_plugin:\n      enabled: true\n");
            var yaml = YamlConfigurationReader.Read(reader);
            var root = Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
            var tasks = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("tasks")]);
            var task = Assert.IsType<YamlMappingNode>(tasks.Children[new YamlScalarNode("series_feed")]);
            Assert.True(task.Children.ContainsKey(new YamlScalarNode("custom_plugin")));
        }

        [Fact]
        public void DatabaseConnectionIsReadOnly()
        {
            var path = Path.Combine(Path.GetTempPath(), $"flexget-compat-{Guid.NewGuid():N}.sqlite");
            try
            {
                using (var setup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
                {
                    setup.Open();
                    using var command = setup.CreateCommand();
                    command.CommandText = "CREATE TABLE sample (id INTEGER PRIMARY KEY);";
                    command.ExecuteNonQuery();
                }

                using var connection = ReadOnlyDatabase.Open(path);
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT COUNT(*) FROM sample;";
                Assert.Equal(0L, read.ExecuteScalar());

                using var write = connection.CreateCommand();
                write.CommandText = "INSERT INTO sample DEFAULT VALUES;";
                Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
