using Dcb.EventSource.MeetingRoom.Room;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.States.Room;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.Reservation;

/// <summary>
///     Corrects the time of a confirmed reservation. It stays the same reservation, so it counts once toward
///     the monthly limit. Cancelling it and creating a new one would count twice.
/// </summary>
public record RescheduleReservation : ICommandWithHandler<RescheduleReservation>
{
    [Required]
    public Guid ReservationId { get; init; }

    [Required]
    public DateTime StartTime { get; init; }

    [Required]
    public DateTime EndTime { get; init; }

    /// <summary>
    ///     The user asking for the change. Only the organizer or an administrator may move a reservation.
    ///     The API sets this from the authenticated user; it is not read from the request body.
    /// </summary>
    public Guid RequestedByUserId { get; init; }

    /// <summary>
    ///     Whether the acting user is an administrator. The API always sets this from the authenticated
    ///     user's role and overwrites any value sent by the client.
    /// </summary>
    public bool ActingUserIsAdmin { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        RescheduleReservation command,
        ICommandContext context)
    {
        var state = (await context.GetStateAsync<ReservationProjector>(new ReservationTag(command.ReservationId))).Payload
            as ReservationState ?? ReservationState.Empty;
        var confirmed = state switch
        {
            ReservationState.ReservationConfirmed value => value,
            ReservationState.ReservationEmpty =>
                throw new CommandRejectedException($"Reservation {command.ReservationId} not found"),
            ReservationState.ReservationDraft
                or ReservationState.ReservationHeld
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected =>
                throw new CommandRejectedException($"Reservation {command.ReservationId} cannot be moved from state: {state.GetType().Name}")
        };

        if (!ReservationAccessRules.IsOrganizerOrAdmin(command.RequestedByUserId, command.ActingUserIsAdmin, confirmed.OrganizerId))
        {
            throw new UnauthorizedAccessException("Only the organizer or an administrator can move this reservation.");
        }

        var rescheduled = confirmed.Reschedule(command.StartTime, command.EndTime, DateTime.UtcNow);

        var room = (await context.GetStateAsync<RoomProjector>(new RoomTag(confirmed.RoomId))).Payload as RoomState
            ?? RoomState.Empty;
        if (!room.IsActive)
        {
            throw new CommandRejectedException("Room is inactive");
        }

        if (room.RequiresApproval)
        {
            throw new CommandRejectedException(
                "This room now requires approval. Cancel the reservation and ask for approval of the new time");
        }

        var reservations = (await context.GetStateAsync<RoomReservationsProjector>(new RoomReservationTag(confirmed.RoomId)))
            .Payload as RoomReservationsState ?? RoomReservationsState.Empty;
        if (reservations.HasConflict(command.StartTime, command.EndTime, confirmed.ReservationId))
        {
            throw new CommandRejectedException("Reservation time conflicts with another held or confirmed reservation");
        }

        return rescheduled.GetEventWithTags();
    }
}
