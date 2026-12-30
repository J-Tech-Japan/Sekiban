using Npgsql;

namespace SekibanDcbDeciderAws.ApiService;

public static class PostgresDatabase
{
    private const int MaxAttempts = 20;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>Creates the database when it does not exist. Waits for a server that is still starting.</summary>
    public static async Task EnsureExistsAsync(string connectionString)
    {
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        if (string.IsNullOrWhiteSpace(database))
        {
            return;
        }

        var server = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false }.ConnectionString;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await CreateIfMissingAsync(server, database);
                return;
            }
            // Another instance created it at the same moment.
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
            {
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new InvalidOperationException(
                    $"The PostgreSQL user cannot create the database '{database}'. Create it beforehand, or allow the user to create databases.", ex);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException && attempt < MaxAttempts)
            {
                await Task.Delay(RetryDelay);
            }
        }
    }

    private static async Task CreateIfMissingAsync(string server, string database)
    {
        await using var connection = new NpgsqlConnection(server);
        await connection.OpenAsync();
        await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @database;", connection);
        exists.Parameters.AddWithValue("database", database);
        if (await exists.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database.Replace("\"", "\"\"")}\";", connection);
        await create.ExecuteNonQueryAsync();
    }
}
