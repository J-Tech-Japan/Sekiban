using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationDraftCreated event
/// </summary>
public static class ReservationDraftCreatedDecider
{
    /// <summary>
    ///     Create a draft. Possible only while the reservation does not exist.
    /// </summary>
    public static ReservationDraftCreated CreateDraft(
        this ReservationState.ReservationEmpty _,
        Guid reservationId,
        Guid roomId,
        Guid organizerId,
        string organizerName,
        DateTime startTime,
        DateTime endTime,
        string purpose,
        List<string> selectedEquipment) =>
        new(reservationId, roomId, organizerId, organizerName, startTime, endTime, purpose, selectedEquipment);

    /// <summary>
    ///     Create a new ReservationDraft from ReservationDraftCreated event
    /// </summary>
    public static ReservationState.ReservationDraft Create(ReservationDraftCreated created) =>
        new(
            created.ReservationId,
            created.RoomId,
            created.OrganizerId,
            created.OrganizerName,
            created.StartTime,
            created.EndTime,
            created.Purpose,
            created.SelectedEquipment ?? []);

    /// <summary>
    ///     Apply ReservationDraftCreated event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationDraftCreated created) =>
        state switch
        {
            ReservationState.ReservationEmpty => Create(created),
            // Ignored: the reservation already exists
            ReservationState.ReservationDraft
                or ReservationState.ReservationHeld
                or ReservationState.ReservationConfirmed
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
