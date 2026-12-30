using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.Interactions.Workflows.Reservation;
using Dcb.MeetingRoomModels.Events.Reservation;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using SekibanDcbDeciderAws.ApiService.Users;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class ReservationEndpoints
{
    public static void MapReservationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/reservations")
            .WithTags("MeetingRoom - Reservations");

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
            .WithName("ConfirmReservation");

        // Only the organizer or an administrator may cancel; the command handler enforces it
        group.MapPost("/{reservationId:guid}/cancel", CancelReservationAsync)
            .WithName("CancelReservation");

        // Only the organizer or an administrator may move it; the command handler enforces it
        group.MapPost("/{reservationId:guid}/reschedule", RescheduleReservationAsync)
            .WithName("RescheduleReservation");

        group.MapPost("/{reservationId:guid}/reject", RejectReservationAsync)
            .WithName("RejectReservation");

        // Workflow endpoints
        group.MapPost("/quick", QuickReservationAsync)
            .WithName("QuickReservation");
    }

    private static async Task<IResult> GetReservationListAsync(
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] MeetingRoomMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListReservationsAsync(null, Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> GetReservationsByRoomAsync(
        Guid roomId,
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] MeetingRoomMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListReservationsAsync(roomId, Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> CreateReservationDraftAsync(
        [FromBody] CreateReservationDraft command,
        ActingUser user,
        [FromServices] ISekibanExecutor executor)
    {
        var updatedCommand = WithOrganizer(command, user);
        var result = await executor.ExecuteAsync(updatedCommand, CancellationToken.None);
        var createdEvent = result.Events.FirstOrDefault(m => m.Payload is ReservationDraftCreated)?.Payload.As<ReservationDraftCreated>();
        return Results.Ok(new
        {
            success = true,
            eventId = result.EventId,
            reservationId = createdEvent?.ReservationId ?? updatedCommand.ReservationId,
            organizerId = user.UserId,
            organizerName = user.DisplayName,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> CommitReservationHoldAsync(
        Guid reservationId,
        [FromBody] CommitReservationHoldRequest request,
        ActingUser user,
        [FromServices] ISekibanExecutor executor)
    {
        var command = new CommitReservationHold
        {
            RequestedByUserId = user.UserId,
            ActingUserIsAdmin = user.IsAdmin,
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
        Administrator _,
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
        ActingUser user,
        [FromServices] ISekibanExecutor executor)
    {
        var command = new CancelReservation
        {
            ReservationId = reservationId,
            RoomId = request.RoomId,
            Reason = request.Reason,
            RequestedByUserId = user.UserId,
            ActingUserIsAdmin = user.IsAdmin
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
        ActingUser user,
        [FromServices] ISekibanExecutor executor)
    {
        var command = new RescheduleReservation
        {
            ReservationId = reservationId,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            RequestedByUserId = user.UserId,
            ActingUserIsAdmin = user.IsAdmin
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
        Administrator administrator,
        [FromServices] ISekibanExecutor executor)
    {
        // Rejecting also records the Rejected approval decision, so the approval request does not stay pending.
        var command = new RejectReservation
        {
            RejectedByUserId = administrator.UserId,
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
        ActingUser user,
        [FromServices] ISekibanExecutor executor)
    {
        var workflow = new QuickReservationWorkflow(executor);
        var result = await workflow.ExecuteAsync(
            request.RoomId,
            user.UserId,
            user.DisplayName,
            request.StartTime,
            request.EndTime,
            request.Purpose,
            request.SelectedEquipment,
            request.ApprovalRequestComment,
            user.IsAdmin);

        return Results.Ok(new
        {
            success = true,
            reservationId = result.ReservationId,
            organizerId = user.UserId,
            organizerName = user.DisplayName,
            sortableUniqueId = result.SortableUniqueId,
            requiresApproval = result.RequiresApproval,
            approvalRequestId = result.ApprovalRequestId
        });
    }

    /// <summary>
    ///     The command comes from the request body, so the fields about the acting user are overwritten here:
    ///     the body cannot name another organizer or claim to be from an administrator.
    /// </summary>
    internal static CreateReservationDraft WithOrganizer(CreateReservationDraft command, ActingUser user) =>
        command with
        {
            OrganizerId = user.UserId,
            OrganizerName = user.DisplayName,
            ActingUserIsAdmin = user.IsAdmin
        };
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
