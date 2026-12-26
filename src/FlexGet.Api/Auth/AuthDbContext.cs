using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace FlexGet.Api.Auth
{
    /// <summary>Independent authentication store; never touches legacy FlexGet state.</summary>
    public sealed class AuthDbContext(DbContextOptions<AuthDbContext> options) : IdentityDbContext<IdentityUser>(options)
    {
        /// <summary>Read-only readiness check; never runs migrations from an HTTP request.</summary>
        public bool CanReadUserStore()
        {
            try
            {
                var connection = new SqliteConnectionStringBuilder(Database.GetConnectionString()) { Mode = SqliteOpenMode.ReadOnly, Pooling = false };
                using var db = new SqliteConnection(connection.ToString()); db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AspNetUsers'";
                return Convert.ToInt32(command.ExecuteScalar()) == 1;
            }
            catch (Exception) { return false; }
        }
    }
}
