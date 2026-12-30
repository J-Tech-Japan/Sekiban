using Dcb.EventSource.MeetingRoom.ApprovalRequest;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.Reservation;

public record CancelReservation : ICommandWithHandler<CancelReservation>
{
    [Required]
    public Guid ReservationId { get; init; }

    /// <summary>
    ///     Kept for API compatibility. The room is taken from the reservation itself.
    /// </summary>
    public Guid RoomId { get; init; }

    [Required]
    [StringLength(500)]
    public string Reason { get; init; } = string.Empty;

    /// <summary>
    ///     The user asking for the cancellation. Only the organizer or an administrator may cancel.
    ///     The API sets this from the authenticated user; it is not read from the request body.
    /// </summary>
    public Guid RequestedByUserId { get; init; }

    /// <summary>
    ///     Whether the acting user is an administrator. The API always sets this from the authenticated
    ///     user's role and overwrites any value sent by the client.
    /// </summary>
    public bool ActingUserIsAdmin { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        CancelReservation command,
        ICommandContext context)
    {
        var tag = new ReservationTag(command.ReservationId);
        var state = (await context.GetStateAsync<ReservationProjector>(tag)).Payload;
        Guid organizerId;
        ReservationCancelled cancelled;
        var nowUtc = DateTime.UtcNow;
        switch (state)
        {
            case ReservationState.ReservationDraft draft:
                (organizerId, cancelled) = (draft.OrganizerId, draft.Cancel(command.Reason, nowUtc));
                break;
            case ReservationState.ReservationHeld held:
                (organizerId, cancelled) = (held.OrganizerId, held.Cancel(command.Reason, nowUtc));
                break;
            case ReservationState.ReservationConfirmed confirmed:
                (organizerId, cancelled) = (confirmed.OrganizerId, confirmed.Cancel(command.Reason, nowUtc));
                break;
            case EmptyTagStatePayload:
            case ReservationState.ReservationEmpty:
                throw new CommandRejectedException($"Reservation {command.ReservationId} not found");
            default:
                throw new CommandRejectedException($"Reservation {command.ReservationId} cannot be cancelled from state: {state.GetType().Name}");
        }

        if (!ReservationAccessRules.IsOrganizerOrAdmin(command.RequestedByUserId, command.ActingUserIsAdmin, organizerId))
        {
            throw new UnauthorizedAccessException("Only the organizer or an administrator can cancel this reservation.");
        }

        // A held reservation that is still waiting for approval also closes its approval request,
        // in the same command, so the request does not stay pending.
        if (state is ReservationState.ReservationHeld { RequiresApproval: true, ApprovalRequestId: { } approvalRequestId })
        {
            var approvalState = await context.GetStateAsync<ApprovalRequestProjector>(new ApprovalRequestTag(approvalRequestId));
            if (approvalState.Payload is ApprovalRequestState.ApprovalRequestPending pending)
            {
                await context.AppendEvent(pending.Withdraw(command.Reason, nowUtc).GetEventWithTags());
            }
        }

        return await context.AppendEvent(cancelled.GetEventWithTags());
    }
}
