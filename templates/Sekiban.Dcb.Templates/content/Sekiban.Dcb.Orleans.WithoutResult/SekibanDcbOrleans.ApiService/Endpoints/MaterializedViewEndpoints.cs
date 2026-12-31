using System.Data.Common;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb.MaterializedView.Orleans;

namespace SekibanDcbOrleans.ApiService.Endpoints;

/// <summary>
///     Read-side endpoints backed by the materialized view.
///     Mirrors the in-memory MultiProjection endpoints so the UI can switch between
///     query modes without changing the rest of the request shape.
/// </summary>
public static class MaterializedViewEndpoints
{
    private const string OpenApiTag = "Materialized View";

    public static void MapMaterializedViewEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var students = endpoints.MapGroup("/mv/students").WithTags(OpenApiTag);
        students.MapGet("/", GetStudentListAsync).WithName("GetStudentListMv");

        var classrooms = endpoints.MapGroup("/mv/classrooms").WithTags(OpenApiTag);
        classrooms.MapGet("/", GetClassRoomListAsync).WithName("GetClassRoomListMv");

        var enrollments = endpoints.MapGroup("/mv/enrollments").WithTags(OpenApiTag);
        enrollments.MapGet("/", GetEnrollmentListAsync).WithName("GetEnrollmentListMv");

        var status = endpoints.MapGroup("/mv").WithTags(OpenApiTag);
        status.MapGet("/status", GetStatusAsync).WithName("GetMaterializedViewStatus");
    }

    private static async Task<IResult> GetStudentListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] IMvOrleansQueryAccessor mvQueryAccessor,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        var context = await mvQueryAccessor.GetAsync(projector, cancellationToken: cancellationToken);
        if (!await TryWaitForReceivedAsync(context, waitForSortableUniqueId, cancellationToken: cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var studentsTable = context.GetRequiredTable(ClassRoomEnrollmentMvV1.StudentsLogicalTable);
        var enrollmentsTable = context.GetRequiredTable(ClassRoomEnrollmentMvV1.EnrollmentsLogicalTable);

        await using var connection = Connect(context);
        await connection.OpenAsync(cancellationToken);

        var (limit, offset) = ResolvePaging(pageNumber, pageSize);
        var items = await connection.ListStudentsAsync(
            studentsTable.PhysicalTable, enrollmentsTable.PhysicalTable, limit, offset, cancellationToken);
        return Results.Ok(items);
    }

    private static async Task<IResult> GetClassRoomListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] IMvOrleansQueryAccessor mvQueryAccessor,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        var context = await mvQueryAccessor.GetAsync(projector, cancellationToken: cancellationToken);
        if (!await TryWaitForReceivedAsync(context, waitForSortableUniqueId, cancellationToken: cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var classRoomsTable = context.GetRequiredTable(ClassRoomEnrollmentMvV1.ClassRoomsLogicalTable);

        await using var connection = Connect(context);
        await connection.OpenAsync(cancellationToken);

        var (limit, offset) = ResolvePaging(pageNumber, pageSize);
        var items = await connection.ListClassRoomsAsync(classRoomsTable.PhysicalTable, limit, offset, cancellationToken);
        return Results.Ok(items);
    }

    private static async Task<IResult> GetEnrollmentListAsync(
        [FromQuery] Guid? classRoomId,
        [FromQuery] Guid? studentId,
        [FromQuery] string? waitForSortableUniqueId,
        [FromServices] IMvOrleansQueryAccessor mvQueryAccessor,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        var context = await mvQueryAccessor.GetAsync(projector, cancellationToken: cancellationToken);
        if (!await TryWaitForReceivedAsync(context, waitForSortableUniqueId, cancellationToken: cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var enrollmentsTable = context.GetRequiredTable(ClassRoomEnrollmentMvV1.EnrollmentsLogicalTable);

        await using var connection = Connect(context);
        await connection.OpenAsync(cancellationToken);

        var rows = await connection.ListEnrollmentsAsync(
            enrollmentsTable.PhysicalTable, classRoomId, studentId, cancellationToken);
        return Results.Ok(rows);
    }

    private static async Task<IResult> GetStatusAsync(
        [FromServices] IMvOrleansQueryAccessor mvQueryAccessor,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        var context = await mvQueryAccessor.GetAsync(projector, cancellationToken: cancellationToken);
        var status = await context.Grain.GetStatusAsync();
        return Results.Ok(new
        {
            databaseType = context.DatabaseType,
            entries = context.Entries,
            status
        });
    }

    //#if (sqlserver)
    private static DbConnection Connect(MvOrleansQueryContext context) =>
        new Microsoft.Data.SqlClient.SqlConnection(context.ConnectionString);
    //#else
    private static DbConnection Connect(MvOrleansQueryContext context) =>
        new Npgsql.NpgsqlConnection(context.ConnectionString);
    //#endif

    private static async Task<bool> TryWaitForReceivedAsync(
        MvOrleansQueryContext context,
        string? sortableUniqueId,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sortableUniqueId))
        {
            return true;
        }

        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await context.Grain.IsSortableUniqueIdReceived(sortableUniqueId))
            {
                return true;
            }
            await Task.Delay(100, cancellationToken);
        }
        return false;
    }

    private static (int Limit, int Offset) ResolvePaging(int? pageNumber, int? pageSize)
    {
        var size = pageSize is > 0 ? pageSize.Value : 20;
        var page = pageNumber is > 0 ? pageNumber.Value : 1;
        return (size, (page - 1) * size);
    }
}
