using Microsoft.Data.SqlClient;

namespace SekibanDcbDecider.ApiService;

public static class SqlServerDatabase
{
    private const int CannotOpenDatabase = 4060;
    private const int CreateDatabaseDenied = 262;
    private const int AlterDatabaseDenied = 5011;
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     Creates the database when it does not exist, and turns READ_COMMITTED_SNAPSHOT on: a query then reads all
    ///     tables of a view at the same moment, and does not wait for an event that is being applied. Azure SQL Database
    ///     has it on from the start. Waits for a server that is still starting.
    /// </summary>
    public static async Task EnsureExistsAsync(string connectionString)
    {
        var until = DateTime.UtcNow + MaxWait;
        while (true)
        {
            try
            {
                if (!await IsReadyAsync(connectionString))
                {
                    await PrepareAsync(connectionString);
                }

                return;
            }
            catch (SqlException ex) when (ex.Number is CreateDatabaseDenied or AlterDatabaseDenied)
            {
                throw new InvalidOperationException(
                    "The SQL Server user cannot create or change the database of the views. Create it beforehand with " +
                    "READ_COMMITTED_SNAPSHOT ON, or give the user the right to do it.", ex);
            }
            // A server that is starting refuses the connection, the login or the database.
            catch (SqlException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(RetryDelay);
            }
        }
    }

    private static async Task<bool> IsReadyAsync(string connectionString)
    {
        try
        {
            await using var connection = await OpenAsync(connectionString, database: null);
            await using var command = new SqlCommand(
                "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID();", connection);
            return await command.ExecuteScalarAsync() is true;
        }
        catch (SqlException ex) when (ex.Number == CannotOpenDatabase)
        {
            return false;
        }
    }

    /// <summary>The lock lets one instance at a time do this. The next one finds the work done.</summary>
    private static async Task PrepareAsync(string connectionString)
    {
        await using var connection = await OpenAsync(connectionString, database: "master");
        await using var command = new SqlCommand(
            """
            EXEC sp_getapplock @Resource = @database, @LockMode = 'Exclusive', @LockOwner = 'Session';
            DECLARE @name nvarchar(258) = QUOTENAME(@database);
            IF DB_ID(@database) IS NULL
                EXEC (N'CREATE DATABASE ' + @name);
            IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID(@database) AND is_read_committed_snapshot_on = 0)
                EXEC (N'ALTER DATABASE ' + @name + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE');
            """, connection);
        command.Parameters.AddWithValue("database", new SqlConnectionStringBuilder(connectionString).InitialCatalog);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString, string? database)
    {
        // Without ConnectRetryCount = 0 the driver waits 10 seconds before it says that the database does not exist.
        var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectRetryCount = 0 };
        builder.InitialCatalog = database ?? builder.InitialCatalog;
        var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
