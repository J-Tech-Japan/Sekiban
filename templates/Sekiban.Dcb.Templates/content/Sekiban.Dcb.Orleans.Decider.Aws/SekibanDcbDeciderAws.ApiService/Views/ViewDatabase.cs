using Npgsql;

namespace SekibanDcbDeciderAws.ApiService.Views;

/// <summary>
///     The PostgreSQL database of the materialized views. It is separate from the other databases, because it holds
///     nothing that cannot be built again from the events.
/// </summary>
public static class ViewDatabase
{
    public const string ConnectionName = "DcbMaterializedViewPostgres";

    /// <summary>
    ///     The connection string <see cref="ConnectionName" />, or a database with this name on the PostgreSQL server
    ///     that the application uses anyway.
    /// </summary>
    public static string ResolveConnectionString(IConfiguration configuration, string? existingServer)
    {
        var configured = configuration.GetConnectionString(ConnectionName);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (string.IsNullOrWhiteSpace(existingServer))
        {
            throw new InvalidOperationException(
                $"The lists of the application are materialized views in PostgreSQL. Set the connection string '{ConnectionName}'.");
        }

        return new NpgsqlConnectionStringBuilder(existingServer) { Database = ConnectionName }.ConnectionString;
    }
}
