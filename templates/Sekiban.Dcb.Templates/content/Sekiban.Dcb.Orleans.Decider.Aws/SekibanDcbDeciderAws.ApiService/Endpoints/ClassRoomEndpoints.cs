using Dcb.EventSource.ClassRoom;
using Dcb.EventSource.MaterializedViews;
using Dcb.ImmutableModels.Tags;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;
using SekibanDcbDeciderAws.ApiService.Exceptions;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class ClassRoomEndpoints
{
    public static void MapClassRoomEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/classrooms")
            .WithTags("ClassRooms");

        group.MapPost("/", CreateClassRoomAsync)
            .WithName("CreateClassRoom");

        group.MapGet("/", GetClassRoomListAsync)
            .WithName("GetClassRoomList");

        group.MapGet("/{classRoomId:guid}", GetClassRoomAsync)
            .WithName("GetClassRoom");
    }

    private static async Task<IResult> CreateClassRoomAsync(
        [FromBody] CreateClassRoom command,
        [FromServices] ISekibanExecutor executor)
    {
        var result = await executor.ExecuteAsync(command, CreateClassRoomHandler.HandleAsync);
        return Results.Ok(new
        {
            classRoomId = command.ClassRoomId,
            eventId = result.EventId,
            sortableUniqueId = result.SortableUniqueId,
            message = "ClassRoom created successfully"
        });
    }

    private static async Task<IResult> GetClassRoomListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] ClassRoomEnrollmentMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListClassRoomsAsync(Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> GetClassRoomAsync(
        Guid classRoomId,
        [FromServices] ISekibanExecutor executor)
    {
        var tag = new ClassRoomTag(classRoomId);
        var state = await executor.GetTagStateAsync(new TagStateId(tag, nameof(ClassRoomProjector)));
        // A tag that was never written comes back as EmptyTagStatePayload: treat it as not found.
        if (state.Payload is EmptyTagStatePayload)
        {
            throw new NotFoundException("ClassRoom", classRoomId);
        }

        return Results.Ok(new
        {
            classRoomId,
            payload = state.Payload as dynamic,
            version = state.Version
        });
    }
}
