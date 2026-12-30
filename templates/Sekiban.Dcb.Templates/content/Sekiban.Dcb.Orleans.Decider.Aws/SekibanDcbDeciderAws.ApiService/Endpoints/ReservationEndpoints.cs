using Dcb.EventSource.MeetingRoom.Queries;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.Interactions.Workflows.Reservation;
using Dcb.MeetingRoomModels.Events.Reservation;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class ReservationEndpoints
{
    public static void MapReservationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/reservations")
            .WithTags("MeetingRoom - Reservations")
            .RequireAuthorization();

        // Query endpoints
        group.MapGet("/", GetReservationListAsync)
            .WithName("GetReservations");

        group.MapGet("/by-room/{roomId:guid}", GetReservationsByRoomAsync)
            .WithName("GetReservationsByRoom");

        // Command endpoints - individual commands
        group.MapPost("/draft", CreateReservationDraftAsync)
            .WithName("CreateReservationDraft");

        // Only the draft's organizer or an administrator may hold it; the command handler enforces it
        group.MapPost("/{reservationId:guid}/hold", CommitReservationHoldAsync)
            .WithName("CommitReservationHold");

        group.MapPost("/{reservationId:guid}/confirm", ConfirmReservationAsync)
            .WithName("ConfirmReservation")
            .RequireAuthorization("AdminOnly");

        // Only the organizer or an administrator may cancel; the command handler enforces it
        group.MapPost("/{reservationId:guid}/cancel", CancelReservationAsync)
            .WithName("CancelReservation");

        // Only the organizer or an administrator may move it; the command handler enforces it
        group.MapPost("/{reservationId:guid}/reschedule", RescheduleReservationAsync)
            .WithName("RescheduleReservation");

        // Rejecting is an approval decision, so it uses the same policy as /approvals
        group.MapPost("/{reservationId:guid}/reject", RejectReservationAsync)
            .WithName("RejectReservation")
            .RequireAuthorization("AdminOnly");

        // Workflow endpoints
        group.MapPost("/quick", QuickReservationAsync)
            .WithName("QuickReservation");
    }

    private static async Task<IResult> GetReservationListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ISekibanExecutor executor)
    {
        pageNumber ??= 1;
        pageSize ??= 100;
        var query = new GetReservationListQuery
        {
            WaitForSortableUniqueId = waitForSortableUniqueId,
            PageNumber = pageNumber,
            PageSize = pageSize
        };
        var result = await executor.QueryAsync(query);
        return Results.Ok(result.Items);
    }

    private static async Task<IResult> GetReservationsByRoomAsync(
        Guid roomId,
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ISekibanExecutor executor)
    {
        pageNumber ??= 1;
        pageSize ??= 100;
        var query = new GetReservationListQuery
        {
            WaitForSortableUniqueId = waitForSortableUniqueId,
            PageNumber = pageNumber,
            PageSize = pageSize,
            RoomId = roomId
        };
        var result = await executor.QueryAsync(query);
        return Results.Ok(result.Items);
    }

    private static async Task<IResult> CreateReservationDraftAsync(
        [FromBody] CreateReservationDraft command,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var organizerResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!organizerResult.IsSuccess)
        {
            return Results.Problem(
                detail: organizerResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var organizer = organizerResult.Organizer!.Value;
        var updatedCommand = ActingUserCommands.ForActingUser(command, organizer);
        var result = await executor.ExecuteAsync(updatedCommand, CancellationToken.None);
        var createdEvent = result.Events.FirstOrDefault(m => m.Payload is ReservationDraftCreated)?.Payload.As<ReservationDraftCreated>();
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = createdEvent?.ReservationId ?? updatedCommand.ReservationId,
            organizerId = organizer.OrganizerId,
            organizerName = organizer.DisplayName,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> CommitReservationHoldAsync(
        Guid reservationId,
        [FromBody] CommitReservationHoldRequest request,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var requesterResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!requesterResult.IsSuccess)
        {
            return Results.Problem(
                detail: requesterResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var command = new CommitReservationHold
        {
            RequestedByUserId = requesterResult.Organizer!.Value.OrganizerId,
            ActingUserIsAdmin = requesterResult.Organizer!.Value.IsAdmin,
            ReservationId = reservationId,
            RoomId = request.RoomId,
            RequiresApproval = request.RequiresApproval,
            ApprovalRequestId = request.ApprovalRequestId,
            ApprovalRequestComment = request.ApprovalRequestComment
        };
        var result = await executor.ExecuteAsync(command, CancellationToken.None);
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = reservationId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> ConfirmReservationAsync(
        Guid reservationId,
        [FromBody] ConfirmReservationRequest request,
        [FromServices] ISekibanExecutor executor)
    {
        var command = new ConfirmReservation
        {
            ReservationId = reservationId,
            RoomId = request.RoomId
        };
        var result = await executor.ExecuteAsync(command, CancellationToken.None);
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = reservationId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> CancelReservationAsync(
        Guid reservationId,
        [FromBody] CancelReservationRequest request,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var requesterResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!requesterResult.IsSuccess)
        {
            return Results.Problem(
                detail: requesterResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var command = new CancelReservation
        {
            ReservationId = reservationId,
            RoomId = request.RoomId,
            Reason = request.Reason,
            RequestedByUserId = requesterResult.Organizer!.Value.OrganizerId,
            ActingUserIsAdmin = requesterResult.Organizer!.Value.IsAdmin
        };
        var result = await executor.ExecuteAsync(command, CancellationToken.None);
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = reservationId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> RescheduleReservationAsync(
        Guid reservationId,
        [FromBody] RescheduleReservationRequest request,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var requesterResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!requesterResult.IsSuccess)
        {
            return Results.Problem(
                detail: requesterResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var command = new RescheduleReservation
        {
            ReservationId = reservationId,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            RequestedByUserId = requesterResult.Organizer!.Value.OrganizerId,
            ActingUserIsAdmin = requesterResult.Organizer!.Value.IsAdmin
        };
        var result = await executor.ExecuteAsync(command, CancellationToken.None);
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = reservationId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> RejectReservationAsync(
        Guid reservationId,
        [FromBody] RejectReservationRequest request,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var rejecterResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!rejecterResult.IsSuccess)
        {
            return Results.Problem(
                detail: rejecterResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // Rejecting also records the Rejected approval decision, so the approval request does not stay pending.
        var command = new RejectReservation
        {
            RejectedByUserId = rejecterResult.Organizer!.Value.OrganizerId,
            ReservationId = reservationId,
            RoomId = request.RoomId,
            ApprovalRequestId = request.ApprovalRequestId,
            Reason = request.Reason
        };
        var result = await executor.ExecuteAsync(command, CancellationToken.None);
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = reservationId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> QuickReservationAsync(
        [FromBody] QuickReservationRequest request,
        HttpContext httpContext,
        [FromServices] ISekibanExecutor executor)
    {
        var organizerResult = ReservationOrganizerResolver.Resolve(httpContext);
        if (!organizerResult.IsSuccess)
        {
            return Results.Problem(
                detail: organizerResult.Error,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var organizer = organizerResult.Organizer!.Value;

        var workflow = new QuickReservationWorkflow(executor);
        var result = await workflow.ExecuteAsync(
            request.RoomId,
            organizer.OrganizerId,
            organizer.DisplayName,
            request.StartTime,
            request.EndTime,
            request.Purpose,
            request.SelectedEquipment,
            request.ApprovalRequestComment,
            organizer.IsAdmin);

        return Results.Ok(new
        {
            success = true,
            reservationId = result.ReservationId,
            organizerId = organizer.OrganizerId,
            organizerName = organizer.DisplayName,
            sortableUniqueId = result.SortableUniqueId,
            requiresApproval = result.RequiresApproval,
            approvalRequestId = result.ApprovalRequestId
        });
    }
}

// Request DTOs
public record CommitReservationHoldRequest(
    Guid RoomId,
    bool RequiresApproval,
    Guid? ApprovalRequestId,
    string? ApprovalRequestComment);
public record ConfirmReservationRequest(Guid RoomId);
public record CancelReservationRequest(Guid RoomId, string Reason);
public record RescheduleReservationRequest(DateTime StartTime, DateTime EndTime);
public record RejectReservationRequest(Guid RoomId, Guid ApprovalRequestId, string Reason);
public record QuickReservationRequest(
    Guid RoomId,
    DateTime StartTime,
    DateTime EndTime,
    string Purpose,
    List<string>? SelectedEquipment = null,
    string? ApprovalRequestComment = null);
