using Dcb.EventSource.MeetingRoom.Room;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.States.Room;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
using System.Linq;
namespace Dcb.EventSource.MeetingRoom.Reservation;

public record CreateReservationDraft : ICommandWithHandler<CreateReservationDraft>
{
    public Guid ReservationId { get; init; }

    [Required]
    public Guid RoomId { get; init; }

    [Required]
    public Guid OrganizerId { get; init; }

    public string? OrganizerName { get; init; }

    [Required]
    public DateTime StartTime { get; init; }

    [Required]
    public DateTime EndTime { get; init; }

    [Required]
    [StringLength(500)]
    public string Purpose { get; init; } = string.Empty;

    public List<string> SelectedEquipment { get; init; } = [];

    /// <summary>
    ///     Whether the organizer (the acting user) is an administrator; administrators are exempt from the
    ///     booking window and the monthly limit. The API always sets this from the authenticated
    ///     user's role and overwrites any value sent by the client.
    /// </summary>
    public bool ActingUserIsAdmin { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        CreateReservationDraft command,
        ICommandContext context)
    {
        var reservationId = command.ReservationId != Guid.Empty ? command.ReservationId : Guid.CreateVersion7();
        // Verify the room exists and get its equipment catalog
        var roomTag = new RoomTag(command.RoomId);
        var roomExists = await context.TagExistsAsync(roomTag);

        if (!roomExists)
        {
            throw new CommandRejectedException($"Room {command.RoomId} not found");
        }

        var roomStateTyped = await context.GetStateAsync<RoomProjector>(roomTag);
        var roomState = roomStateTyped.Payload as RoomState ?? RoomState.Empty;

        // Verify the reservation doesn't already exist
        var reservationTag = new ReservationTag(reservationId);
        var exists = await context.TagExistsAsync(reservationTag);
        if (exists)
        {
            throw new CommandRejectedException($"Reservation {reservationId} already exists");
        }

        // Validate times
        if (command.EndTime <= command.StartTime)
        {
            throw new CommandRejectedException("End time must be after start time");
        }

        if (command.StartTime < DateTime.UtcNow)
        {
            throw new CommandRejectedException("Cannot create reservation in the past");
        }

        await ReservationCreationRules.ValidateAsync(context, command.OrganizerId, command.StartTime, command.ActingUserIsAdmin);

        if (!roomState.IsActive)
        {
            throw new CommandRejectedException("Room is inactive");
        }

        var selectedEquipment = ReservationCreationRules.NormalizeSelectedEquipment(
            command.SelectedEquipment, roomState.Equipment);

        return new ReservationState.ReservationEmpty().CreateDraft(
            reservationId,
            command.RoomId,
            command.OrganizerId,
            command.OrganizerName ?? string.Empty,
            command.StartTime,
            command.EndTime,
            command.Purpose,
            selectedEquipment)
            .GetEventWithTags();
    }
}
