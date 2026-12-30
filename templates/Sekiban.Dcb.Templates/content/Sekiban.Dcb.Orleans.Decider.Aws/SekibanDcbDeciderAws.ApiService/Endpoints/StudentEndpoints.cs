using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.Student;
using Dcb.ImmutableModels.Tags;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;
using SekibanDcbDeciderAws.ApiService.Exceptions;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class StudentEndpoints
{
    public static void MapStudentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/students")
            .WithTags("Students");

        group.MapPost("/", CreateStudentAsync)
            .WithName("CreateStudent");

        group.MapGet("/", GetStudentListAsync)
            .WithName("GetStudentList");

        group.MapGet("/{studentId:guid}", GetStudentAsync)
            .WithName("GetStudent");
    }

    private static async Task<IResult> CreateStudentAsync(
        [FromBody] CreateStudent command,
        [FromServices] ISekibanExecutor executor)
    {
        var execution = await executor.ExecuteAsync(command);
        return Results.Ok(new
        {
            studentId = command.StudentId,
            eventId = execution.EventId,
            sortableUniqueId = execution.SortableUniqueId,
            message = "Student created successfully"
        });
    }

    private static async Task<IResult> GetStudentListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListStudentsAsync(Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> GetStudentAsync(
        Guid studentId,
        [FromServices] ISekibanExecutor executor)
    {
        var tag = new StudentTag(studentId);
        var state = await executor.GetTagStateAsync(new TagStateId(tag, nameof(StudentProjector)));
        // A tag that was never written comes back as EmptyTagStatePayload: treat it as not found.
        if (state.Payload is EmptyTagStatePayload)
        {
            throw new NotFoundException("Student", studentId);
        }

        return Results.Ok(new
        {
            studentId,
            payload = state.Payload as dynamic,
            version = state.Version
        });
    }
}
