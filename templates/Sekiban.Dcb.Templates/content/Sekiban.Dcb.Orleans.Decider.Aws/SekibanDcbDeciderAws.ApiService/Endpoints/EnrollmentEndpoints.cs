using Dcb.EventSource.Enrollment;
using Dcb.EventSource.MaterializedViews;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class EnrollmentEndpoints
{
    public static void MapEnrollmentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/enrollments")
            .WithTags("Enrollments");

        group.MapGet("/", GetEnrollmentListAsync)
            .WithName("GetEnrollmentList");

        group.MapPost("/add", EnrollStudentAsync)
            .WithName("EnrollStudent");

        group.MapPost("/drop", DropStudentAsync)
            .WithName("DropStudent");
    }

    private static async Task<IResult> GetEnrollmentListAsync(
        [FromQuery] Guid? classRoomId,
        [FromQuery] Guid? studentId,
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListEnrollmentsAsync(classRoomId, studentId, Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> EnrollStudentAsync(
        [FromBody] EnrollStudentInClassRoom command,
        [FromServices] ISekibanExecutor executor)
    {
        var result = await executor.ExecuteAsync(command, EnrollStudentInClassRoomHandler.HandleAsync);
        return Results.Ok(new
        {
            studentId = command.StudentId,
            classRoomId = command.ClassRoomId,
            eventId = result.EventId,
            sortableUniqueId = result.SortableUniqueId,
            message = "Student enrolled successfully"
        });
    }

    private static async Task<IResult> DropStudentAsync(
        [FromBody] DropStudentFromClassRoom command,
        [FromServices] ISekibanExecutor executor)
    {
        var result = await executor.ExecuteAsync(command, DropStudentFromClassRoomHandler.HandleAsync);
        return Results.Ok(new
        {
            studentId = command.StudentId,
            classRoomId = command.ClassRoomId,
            eventId = result.EventId,
            sortableUniqueId = result.SortableUniqueId,
            message = "Student dropped successfully"
        });
    }
}
