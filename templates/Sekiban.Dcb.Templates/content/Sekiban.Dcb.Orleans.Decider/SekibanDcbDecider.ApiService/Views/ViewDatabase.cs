//#if (postgres)
using Npgsql;

//#endif
namespace SekibanDcbDecider.ApiService.Views;

//#if (sqlserver)
/// <summary>
///     The SQL Server database of the materialized views. It holds nothing that cannot be built again from the events.
/// </summary>
public static class ViewDatabase
{
    public const string ConnectionName = "DcbMaterializedViewSqlServer";

    public static string ResolveConnectionString(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString(ConnectionName);
        return !string.IsNullOrWhiteSpace(configured)
            ? configured
            : throw new InvalidOperationException(
                $"The lists of the application are materialized views in SQL Server. Set the connection string '{ConnectionName}'.");
    }
}
//#else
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
//#endif
