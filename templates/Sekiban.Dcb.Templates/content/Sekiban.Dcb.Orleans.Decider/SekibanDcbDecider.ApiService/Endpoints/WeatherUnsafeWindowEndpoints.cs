using Dapper;
using Dcb.EventSource.MaterializedViews;
using Microsoft.AspNetCore.Mvc;
//#if (sqlserver)
using Microsoft.Data.SqlClient;
using Registration = Sekiban.Dcb.MaterializedView.SqlServer.UnsafeWindowMvSqlServerRegistration;
using SchemaResolver = Sekiban.Dcb.MaterializedView.SqlServer.UnsafeWindowMvSqlServerSchemaResolver;
//#else
using Npgsql;
using Registration = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvRegistration;
using SchemaResolver = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvSchemaResolver;
//#endif

namespace SekibanDcbDecider.ApiService.Endpoints;

/// <summary>
///     The sample of the unsafe window view: reads through the generated views <c>current</c> and
///     <c>current_live</c>, and counters for diagnostics.
/// </summary>
public static class WeatherUnsafeWindowEndpoints
{
    public static void MapWeatherUnsafeWindowEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var uwmvResolverKey = Registration.SchemaResolverKey<WeatherForecastUnsafeWindowMvV1>();
        var uwmvConnectionKey = Registration.ConnectionStringKey<WeatherForecastUnsafeWindowMvV1>();

        endpoints
            .MapGet(
                "/weatherforecast-uwmv",
                async (
                    [FromServices] IServiceProvider sp,
                    [FromQuery] bool? includeDeleted,
                    CancellationToken ct) =>
                {
                    var resolver = sp.GetRequiredKeyedService<SchemaResolver>(uwmvResolverKey);
                    var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                    //#if (sqlserver)
                    await using var connection = new SqlConnection(connectionString);
                    //#else
                    await using var connection = new NpgsqlConnection(connectionString);
                    //#endif
                    await connection.OpenAsync(ct);

                    var view = (includeDeleted ?? false) ? resolver.CurrentView : resolver.CurrentLiveView;
                    // Select only business columns (plus opt-in metadata) so the response shape is
                    // stable even if the framework adds or renames internal UWMV metadata columns.
                    var rows = await SqlMapper.QueryAsync<WeatherForecastUnsafeMvReadModel>(
                        connection,
                        new CommandDefinition(
                            $"""
                            SELECT forecast_id, location, forecast_date, temperature_c, summary,
                                   _is_deleted, _last_event_version, _last_sortable_unique_id
                            FROM {view}
                            //#if (sqlserver)
                            ORDER BY forecast_date DESC, CONVERT(CHAR(36), forecast_id)
                            //#else
                            ORDER BY forecast_date DESC, forecast_id
                            //#endif
                            """,
                            cancellationToken: ct));
                    return Results.Ok(rows);
                })
            .WithName("GetWeatherForecastUnsafeWindowMv");

        endpoints
            .MapGet(
                "/weatherforecast-uwmv/diagnostics",
                async (
                    [FromServices] IServiceProvider sp,
                    CancellationToken ct) =>
                {
                    var resolver = sp.GetRequiredKeyedService<SchemaResolver>(uwmvResolverKey);
                    var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                    //#if (sqlserver)
                    await using var connection = new SqlConnection(connectionString);
                    //#else
                    await using var connection = new NpgsqlConnection(connectionString);
                    //#endif
                    await connection.OpenAsync(ct);

                    var safeCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable}", cancellationToken: ct));
                    var unsafeCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable}", cancellationToken: ct));
                    var needsRebuildCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable} WHERE _needs_rebuild = @Yes", new { Yes = true }, cancellationToken: ct));
                    var tombstoneCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable} WHERE _is_deleted = @Yes", new { Yes = true }, cancellationToken: ct));

                    return Results.Ok(new
                    {
                        safeTable = resolver.SafeTable,
                        unsafeTable = resolver.UnsafeTable,
                        currentView = resolver.CurrentView,
                        currentLiveView = resolver.CurrentLiveView,
                        safeCount,
                        unsafeCount,
                        needsRebuildCount,
                        tombstoneCount
                    });
                })
            .WithName("GetWeatherForecastUnsafeWindowMvDiagnostics");
    }
}

// The columns are named, not `SELECT *`, so columns that the framework adds do not change the response.
public sealed record WeatherForecastUnsafeMvReadModel(
    Guid ForecastId,
    string Location,
    DateOnly ForecastDate,
    int TemperatureC,
    string? Summary,
    bool IsDeleted,
    long LastEventVersion,
    string LastSortableUniqueId);
