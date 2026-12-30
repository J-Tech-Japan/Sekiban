using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationRejected event
/// </summary>
public static class ReservationRejectedDecider
{
    /// <summary>
    ///     Reject the reservation. Possible only while it is held and requires approval.
    /// </summary>
    public static ReservationRejected Reject(
        this ReservationState.ReservationHeld held,
        Guid approvalRequestId,
        string reason,
        DateTime rejectedAt)
    {
        Validate(held);
        return new ReservationRejected(held.ReservationId, held.RoomId, approvalRequestId, reason, rejectedAt);
    }

    public static void Validate(this ReservationState.ReservationHeld state)
    {
        if (!state.RequiresApproval)
        {
            throw new CommandRejectedException("Reservation does not require approval");
        }
    }

    /// <summary>
    ///     Apply ReservationRejected event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationRejected rejected) =>
        state switch
        {
            ReservationState.ReservationHeld held when held.RequiresApproval =>
                new ReservationState.ReservationRejected(
                    held.ReservationId,
                    held.RoomId,
                    held.OrganizerId,
                    held.OrganizerName,
                    held.StartTime,
                    held.EndTime,
                    held.Purpose,
                    held.SelectedEquipment,
                    rejected.ApprovalRequestId,
                    held.ApprovalRequestComment,
                    rejected.Reason,
                    rejected.RejectedAt),
            // Ignored: only a held reservation that requires approval can be rejected
            ReservationState.ReservationEmpty
                or ReservationState.ReservationDraft
                or ReservationState.ReservationHeld
                or ReservationState.ReservationConfirmed
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
