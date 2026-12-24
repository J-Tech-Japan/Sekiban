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

public record UpdateReservationDetails : ICommandWithHandler<UpdateReservationDetails>
{
    [Required]
    public Guid ReservationId { get; init; }

    [Required]
    public Guid RoomId { get; init; }

    [StringLength(200)]
    public string? Title { get; init; }

    [StringLength(1000)]
    public string? Description { get; init; }

    [Range(1, 1000)]
    public int? AttendeeCount { get; init; }

    public bool? HasExternalGuests { get; init; }

    public Dictionary<string, int>? RequiredEquipment { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        UpdateReservationDetails command,
        ICommandContext context)
    {
        var tag = new ReservationTag(command.ReservationId);
        var state = (await context.GetStateAsync<ReservationProjector>(tag)).Payload;
        Guid roomId;
        switch (state)
        {
            case ReservationState.ReservationDraft draft:
                ReservationDetailsUpdatedDecider.Validate(draft);
                roomId = draft.RoomId;
                break;
            case ReservationState.ReservationHeld held:
                ReservationDetailsUpdatedDecider.Validate(held);
                roomId = held.RoomId;
                break;
            case ReservationState.ReservationConfirmed confirmed:
                ReservationDetailsUpdatedDecider.Validate(confirmed);
                roomId = confirmed.RoomId;
                break;
            case EmptyTagStatePayload:
            case ReservationState.ReservationEmpty:
                throw new CommandRejectedException($"Reservation {command.ReservationId} not found");
            default:
                throw new CommandRejectedException($"Reservation {command.ReservationId} cannot be updated from state: {state.GetType().Name}");
        }

        return new ReservationDetailsUpdated(
            command.ReservationId,
            roomId,
            command.Title,
            command.Description,
            command.AttendeeCount,
            command.HasExternalGuests,
            command.RequiredEquipment)
            .GetEventWithTags();
    }
}
