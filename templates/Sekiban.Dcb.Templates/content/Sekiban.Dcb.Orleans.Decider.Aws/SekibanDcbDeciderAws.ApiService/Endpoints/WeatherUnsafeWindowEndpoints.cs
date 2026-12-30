using Dapper;
using Dcb.EventSource.MaterializedViews;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Sekiban.Dcb.MaterializedView.Postgres;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

/// <summary>
///     The sample of the unsafe window view: reads through the generated views <c>current</c> and
///     <c>current_live</c>, and counters for diagnostics.
/// </summary>
public static class WeatherUnsafeWindowEndpoints
{
    public static void MapWeatherUnsafeWindowEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var uwmvResolverKey = UnsafeWindowMvRegistration
            .SchemaResolverKey<WeatherForecastUnsafeWindowMvV1>();
        var uwmvConnectionKey = UnsafeWindowMvRegistration
            .ConnectionStringKey<WeatherForecastUnsafeWindowMvV1>();

        endpoints
            .MapGet(
                "/weatherforecast-uwmv",
                async (
                    [FromServices] IServiceProvider sp,
                    [FromQuery] bool? includeDeleted,
                    CancellationToken ct) =>
                {
                    var resolver = sp.GetRequiredKeyedService<UnsafeWindowMvSchemaResolver>(uwmvResolverKey);
                    var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                    await using var connection = new NpgsqlConnection(connectionString);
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
                            ORDER BY forecast_date DESC, forecast_id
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
                    var resolver = sp.GetRequiredKeyedService<UnsafeWindowMvSchemaResolver>(uwmvResolverKey);
                    var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(ct);

                    var safeCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable}", cancellationToken: ct));
                    var unsafeCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable}", cancellationToken: ct));
                    var needsRebuildCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable} WHERE _needs_rebuild = TRUE", cancellationToken: ct));
                    var tombstoneCount = await SqlMapper.ExecuteScalarAsync<long>(
                        connection,
                        new CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable} WHERE _is_deleted = TRUE", cancellationToken: ct));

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
