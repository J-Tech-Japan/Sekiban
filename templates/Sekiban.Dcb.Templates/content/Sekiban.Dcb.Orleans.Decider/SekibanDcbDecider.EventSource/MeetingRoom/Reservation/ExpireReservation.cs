using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.Reservation;

public record ExpireReservation : ICommandWithHandler<ExpireReservation>
{
    [Required]
    public Guid ReservationId { get; init; }

    [Required]
    public Guid RoomId { get; init; }

    [Required]
    [StringLength(500)]
    public string Reason { get; init; } = string.Empty;

    public Guid? PoolId { get; init; }

    public Guid? HoldId { get; init; }

    public Guid? ApprovalRequestId { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        ExpireReservation command,
        ICommandContext context)
    {
        var tag = new ReservationTag(command.ReservationId);
        var state = (await context.GetStateAsync<ReservationProjector>(tag)).Payload;
        Guid roomId;
        DateTime startTime, endTime;
        switch (state)
        {
            case ReservationState.ReservationDraft draft:
                ReservationExpiredDecider.Validate(draft);
                (roomId, startTime, endTime) = (draft.RoomId, draft.StartTime, draft.EndTime);
                break;
            case ReservationState.ReservationHeld held:
                ReservationExpiredDecider.Validate(held);
                (roomId, startTime, endTime) = (held.RoomId, held.StartTime, held.EndTime);
                break;
            case EmptyTagStatePayload:
            case ReservationState.ReservationEmpty:
                throw new CommandRejectedException($"Reservation {command.ReservationId} not found");
            default:
                throw new CommandRejectedException($"Reservation {command.ReservationId} cannot be expired from state: {state.GetType().Name}");
        }

        return new ReservationExpiredCommitted(
            command.ReservationId,
            roomId,
            startTime,
            endTime,
            DateTime.UtcNow,
            command.Reason,
            command.PoolId,
            command.HoldId,
            command.ApprovalRequestId)
            .GetEventWithTags();
    }
}
