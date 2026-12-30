using Dcb.MeetingRoomModels.Events.ApprovalRequest;
namespace Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;

/// <summary>
///     Decider for ApprovalRequestWithdrawn event
/// </summary>
public static class ApprovalRequestWithdrawnDecider
{
    /// <summary>
    ///     Withdraw the request. Possible only while it is pending.
    /// </summary>
    public static ApprovalRequestWithdrawn Withdraw(
        this ApprovalRequestState.ApprovalRequestPending pending,
        string reason,
        DateTime withdrawnAt) =>
        new(pending.ApprovalRequestId, pending.ReservationId, reason, withdrawnAt);

    /// <summary>
    ///     Apply ApprovalRequestWithdrawn event to ApprovalRequestState
    /// </summary>
    public static ApprovalRequestState Evolve(this ApprovalRequestState state, ApprovalRequestWithdrawn withdrawn) =>
        state switch
        {
            ApprovalRequestState.ApprovalRequestPending pending => new ApprovalRequestState.ApprovalRequestWithdrawn(
                pending.ApprovalRequestId,
                pending.ReservationId,
                pending.RoomId,
                pending.RequesterId,
                new List<Guid>(pending.ApproverIds),
                pending.RequestedAt,
                pending.RequestComment,
                withdrawn.Reason,
                withdrawn.WithdrawnAt),
            // Ignored: only a pending request can be withdrawn
            ApprovalRequestState.ApprovalRequestEmpty
                or ApprovalRequestState.ApprovalRequestApproved
                or ApprovalRequestState.ApprovalRequestRejected
                or ApprovalRequestState.ApprovalRequestWithdrawn => state,
            _ => throw new InvalidOperationException($"Unknown approval request state {state.GetType().Name}")
        };
}
