using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationHoldCommitted event
/// </summary>
public static class ReservationHoldCommittedDecider
{
    /// <summary>
    ///     Hold the room. Possible only for a draft.
    /// </summary>
    public static ReservationHoldCommitted CommitHold(
        this ReservationState.ReservationDraft draft,
        DateTime nowUtc,
        bool requiresApproval,
        Guid? approvalRequestId,
        string? approvalRequestComment)
    {
        Validate(draft, nowUtc);
        return new ReservationHoldCommitted(
            draft.ReservationId,
            draft.RoomId,
            draft.OrganizerId,
            draft.OrganizerName,
            draft.StartTime,
            draft.EndTime,
            draft.Purpose,
            requiresApproval,
            approvalRequestId,
            approvalRequestComment,
            draft.SelectedEquipment);
    }

    /// <summary>
    ///     Validate preconditions for committing hold
    /// </summary>
    public static void Validate(this ReservationState.ReservationDraft state, DateTime nowUtc)
    {
        if (state.StartTime <= nowUtc)
        {
            throw new CommandRejectedException("Cannot commit hold for past or current time");
        }

        if (state.EndTime <= state.StartTime)
        {
            throw new CommandRejectedException("End time must be after start time");
        }
    }

    /// <summary>
    ///     Create the held state from ReservationHoldCommitted event
    /// </summary>
    public static ReservationState.ReservationHeld Create(ReservationHoldCommitted committed) =>
        new(
            committed.ReservationId,
            committed.RoomId,
            committed.OrganizerId,
            committed.OrganizerName,
            committed.StartTime,
            committed.EndTime,
            committed.Purpose,
            committed.SelectedEquipment ?? [],
            committed.RequiresApproval,
            committed.ApprovalRequestId,
            committed.ApprovalRequestComment);

    /// <summary>
    ///     Apply ReservationHoldCommitted event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationHoldCommitted committed) =>
        state switch
        {
            ReservationState.ReservationDraft _ => Create(committed),
            // Ignored: only a draft can be held
            ReservationState.ReservationEmpty
                or ReservationState.ReservationHeld
                or ReservationState.ReservationConfirmed
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
