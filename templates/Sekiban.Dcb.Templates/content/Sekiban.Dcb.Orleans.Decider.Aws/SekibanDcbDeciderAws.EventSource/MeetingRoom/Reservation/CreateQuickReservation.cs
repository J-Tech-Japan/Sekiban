using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.States.Room;
using Dcb.MeetingRoomModels.Tags;
using Dcb.EventSource.MeetingRoom.Room;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;

namespace Dcb.EventSource.MeetingRoom.Reservation;

public record CreateQuickReservation : ICommandWithHandler<CreateQuickReservation>
{
    [Required]
    public Guid ReservationId { get; init; }

    [Required]
    public Guid RoomId { get; init; }

    [Required]
    public Guid OrganizerId { get; init; }

    public string OrganizerName { get; init; } = string.Empty;

    [Required]
    public DateTime StartTime { get; init; }

    [Required]
    public DateTime EndTime { get; init; }

    [Required]
    [StringLength(500)]
    public string Purpose { get; init; } = string.Empty;

    public Guid? ApprovalRequestId { get; init; }

    public string? ApprovalRequestComment { get; init; }

    public List<string> SelectedEquipment { get; init; } = [];

    /// <summary>
    ///     Whether the organizer (the acting user) is an administrator; administrators are exempt from the
    ///     booking window and the monthly limit. The API always sets this from the authenticated
    ///     user's role and overwrites any value sent by the client.
    /// </summary>
    public bool ActingUserIsAdmin { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        CreateQuickReservation command,
        ICommandContext context)
    {
        if (command.EndTime <= command.StartTime)
        {
            throw new CommandRejectedException("End time must be after start time");
        }

        if (command.StartTime < DateTime.UtcNow)
        {
            throw new CommandRejectedException("Cannot create reservation in the past");
        }

        await ReservationCreationRules.ValidateAsync(context, command.OrganizerId, command.StartTime, command.ActingUserIsAdmin);

        var roomTag = new RoomTag(command.RoomId);
        if (!await context.TagExistsAsync(roomTag))
        {
            throw new CommandRejectedException($"Room {command.RoomId} not found");
        }

        var roomStateTyped = await context.GetStateAsync<RoomProjector>(roomTag);
        if (roomStateTyped.Payload is not RoomState roomState || roomState.RoomId == Guid.Empty)
        {
            throw new CommandRejectedException($"Room {command.RoomId} not found");
        }

        var reservationTag = new ReservationTag(command.ReservationId);
        if (await context.TagExistsAsync(reservationTag))
        {
            throw new CommandRejectedException($"Reservation {command.ReservationId} already exists");
        }

        var selectedEquipment = NormalizeSelectedEquipment(command.SelectedEquipment, roomState.Equipment);
        var requiresApproval = roomState.RequiresApproval;

        var roomReservationsStateTyped = await context.GetStateAsync<RoomReservationsProjector>(
            new RoomReservationTag(command.RoomId));
        var roomReservationsState = roomReservationsStateTyped.Payload as RoomReservationsState
            ?? RoomReservationsState.Empty;

        if (roomReservationsState.HasConflict(command.StartTime, command.EndTime, command.ReservationId))
        {
            throw new CommandRejectedException("Reservation time conflicts with another held or confirmed reservation");
        }

        await context.AppendEvent(new ReservationDraftCreated(
            command.ReservationId,
            command.RoomId,
            command.OrganizerId,
            command.OrganizerName,
            command.StartTime,
            command.EndTime,
            command.Purpose,
            selectedEquipment).GetEventWithTags());

        Guid? approvalRequestId = null;
        if (requiresApproval)
        {
            approvalRequestId = command.ApprovalRequestId;
            if (approvalRequestId is null)
            {
                throw new CommandRejectedException("Approval request is required for this room");
            }

            await context.AppendEvent(new ApprovalFlowStarted(
                approvalRequestId.Value,
                command.ReservationId,
                command.RoomId,
                command.OrganizerId,
                [],
                DateTime.UtcNow,
                command.ApprovalRequestComment).GetEventWithTags());
        }

        var holdEvent = new ReservationHoldCommitted(
            command.ReservationId,
            command.RoomId,
            command.OrganizerId,
            command.OrganizerName,
            command.StartTime,
            command.EndTime,
            command.Purpose,
            requiresApproval,
            approvalRequestId,
            requiresApproval ? command.ApprovalRequestComment : null,
            selectedEquipment).GetEventWithTags();

        if (requiresApproval)
        {
            return await context.AppendEvent(holdEvent);
        }

        await context.AppendEvent(holdEvent);
        return await context.AppendEvent(new ReservationConfirmed(
            command.ReservationId,
            command.RoomId,
            command.OrganizerId,
            command.StartTime,
            command.EndTime,
            command.Purpose,
            DateTime.UtcNow,
            null).GetEventWithTags());
    }

    private static List<string> NormalizeSelectedEquipment(
        List<string> selectedEquipment,
        IReadOnlyCollection<string> roomEquipment)
    {
        if (selectedEquipment.Count == 0)
        {
            return [];
        }

        var trimmedSelections = selectedEquipment
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .ToList();

        if (trimmedSelections.Count == 0)
        {
            return [];
        }

        var availableEquipment = roomEquipment
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var invalidSelections = trimmedSelections
            .Where(item => !availableEquipment.Contains(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (invalidSelections.Count > 0)
        {
            throw new CommandRejectedException(
                $"Selected equipment is not available for this room: {string.Join(", ", invalidSelections)}");
        }

        return trimmedSelections
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
