using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationConfirmed event
/// </summary>
public static class ReservationConfirmedDecider
{
    /// <summary>
    ///     Confirm the reservation. Possible only while the room is held and before the start.
    /// </summary>
    public static ReservationConfirmed Confirm(
        this ReservationState.ReservationHeld held,
        DateTime confirmedAt,
        string? approvalDecisionComment)
    {
        Validate(held, confirmedAt);
        return new ReservationConfirmed(
            held.ReservationId,
            held.RoomId,
            held.OrganizerId,
            held.StartTime,
            held.EndTime,
            held.Purpose,
            confirmedAt,
            approvalDecisionComment);
    }

    /// <summary>
    ///     Validate preconditions for confirming reservation
    /// </summary>
    public static void Validate(this ReservationState.ReservationHeld state, DateTime nowUtc)
    {
        if (state.StartTime <= nowUtc)
        {
            throw new CommandRejectedException("Cannot confirm a reservation whose start time has passed");
        }

        if (state.RequiresApproval && state.ApprovalRequestId == null)
        {
            throw new CommandRejectedException("Approval request is required before confirmation");
        }
    }

    /// <summary>
    ///     Apply ReservationConfirmed event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationConfirmed confirmed) =>
        state switch
        {
            ReservationState.ReservationHeld held => new ReservationState.ReservationConfirmed(
                held.ReservationId,
                held.RoomId,
                held.OrganizerId,
                held.OrganizerName,
                held.StartTime,
                held.EndTime,
                held.Purpose,
                held.SelectedEquipment,
                confirmed.ConfirmedAt,
                held.ApprovalRequestId,
                held.ApprovalRequestComment,
                confirmed.ApprovalDecisionComment),
            // Ignored: only a held reservation can be confirmed
            ReservationState.ReservationEmpty
                or ReservationState.ReservationDraft
                or ReservationState.ReservationConfirmed
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
