using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationCancelled event
/// </summary>
public static class ReservationCancelledDecider
{
    /// <summary>
    ///     Cancel a draft. Possible at any time, so a draft never gets stuck.
    /// </summary>
    public static ReservationCancelled Cancel(
        this ReservationState.ReservationDraft draft,
        string reason,
        DateTime cancelledAt) =>
        new(draft.ReservationId, draft.RoomId, draft.StartTime, draft.EndTime, reason, cancelledAt);

    /// <summary>
    ///     Cancel a held reservation. Possible at any time, so a hold never gets stuck.
    /// </summary>
    public static ReservationCancelled Cancel(
        this ReservationState.ReservationHeld held,
        string reason,
        DateTime cancelledAt) =>
        new(held.ReservationId, held.RoomId, held.StartTime, held.EndTime, reason, cancelledAt);

    /// <summary>
    ///     Cancel a confirmed reservation. Possible until it is over.
    /// </summary>
    public static ReservationCancelled Cancel(
        this ReservationState.ReservationConfirmed confirmed,
        string reason,
        DateTime cancelledAt)
    {
        Validate(confirmed, cancelledAt);
        return new ReservationCancelled(
            confirmed.ReservationId, confirmed.RoomId, confirmed.StartTime, confirmed.EndTime, reason, cancelledAt);
    }

    /// <summary>
    ///     Validate preconditions for cancelling a confirmed reservation
    /// </summary>
    public static void Validate(this ReservationState.ReservationConfirmed state, DateTime nowUtc)
    {
        if (state.EndTime <= nowUtc)
        {
            throw new CommandRejectedException("A reservation that is over cannot be cancelled");
        }
    }

    /// <summary>
    ///     Apply ReservationCancelled event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationCancelled cancelled) =>
        state switch
        {
            ReservationState.ReservationDraft draft => new ReservationState.ReservationCancelled(
                draft.ReservationId,
                draft.RoomId,
                draft.OrganizerId,
                draft.OrganizerName,
                draft.StartTime,
                draft.EndTime,
                draft.Purpose,
                draft.SelectedEquipment,
                null,
                cancelled.Reason,
                cancelled.CancelledAt),
            ReservationState.ReservationHeld held => new ReservationState.ReservationCancelled(
                held.ReservationId,
                held.RoomId,
                held.OrganizerId,
                held.OrganizerName,
                held.StartTime,
                held.EndTime,
                held.Purpose,
                held.SelectedEquipment,
                held.ApprovalRequestComment,
                cancelled.Reason,
                cancelled.CancelledAt),
            ReservationState.ReservationConfirmed confirmed => new ReservationState.ReservationCancelled(
                confirmed.ReservationId,
                confirmed.RoomId,
                confirmed.OrganizerId,
                confirmed.OrganizerName,
                confirmed.StartTime,
                confirmed.EndTime,
                confirmed.Purpose,
                confirmed.SelectedEquipment,
                confirmed.ApprovalRequestComment,
                cancelled.Reason,
                cancelled.CancelledAt),
            // Ignored: there is nothing to cancel, or the reservation has already ended
            ReservationState.ReservationEmpty
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
