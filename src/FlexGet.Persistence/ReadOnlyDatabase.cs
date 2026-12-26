using Microsoft.Data.Sqlite;

namespace FlexGet.Persistence
{
    public static class ReadOnlyDatabase
    {
        public static SqliteConnection Open(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString());
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
    }
}
