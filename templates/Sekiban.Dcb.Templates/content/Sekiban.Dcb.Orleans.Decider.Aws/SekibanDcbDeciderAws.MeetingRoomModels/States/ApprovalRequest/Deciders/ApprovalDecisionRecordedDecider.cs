using Dcb.MeetingRoomModels.Events.ApprovalRequest;
namespace Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;

/// <summary>
///     Decider for ApprovalDecisionRecorded event
/// </summary>
public static class ApprovalDecisionRecordedDecider
{
    /// <summary>
    ///     Approve or reject the request. Possible only while it is pending.
    /// </summary>
    public static ApprovalDecisionRecorded Decide(
        this ApprovalRequestState.ApprovalRequestPending pending,
        Guid approverId,
        ApprovalDecision decision,
        string? comment,
        DateTime decidedAt)
    {
        Validate(pending, approverId);
        return new ApprovalDecisionRecorded(
            pending.ApprovalRequestId, pending.ReservationId, approverId, decision, comment, decidedAt);
    }

    /// <summary>
    ///     Validate preconditions for recording decision
    /// </summary>
    public static void Validate(this ApprovalRequestState.ApprovalRequestPending state, Guid approverId)
    {
        if (state.ApproverIds.Count > 0 && !state.ApproverIds.Contains(approverId))
        {
            throw new CommandRejectedException($"User {approverId} is not an authorized approver");
        }
    }

    /// <summary>
    ///     Apply ApprovalDecisionRecorded event to ApprovalRequestState
    /// </summary>
    public static ApprovalRequestState Evolve(this ApprovalRequestState state, ApprovalDecisionRecorded recorded) =>
        state switch
        {
            ApprovalRequestState.ApprovalRequestPending pending => recorded.Decision switch
            {
                ApprovalDecision.Approved => new ApprovalRequestState.ApprovalRequestApproved(
                    pending.ApprovalRequestId,
                    pending.ReservationId,
                    pending.RoomId,
                    pending.RequesterId,
                    new List<Guid>(pending.ApproverIds),
                    recorded.ApproverId,
                    recorded.Comment,
                    recorded.DecidedAt,
                    pending.RequestComment,
                    pending.RequestedAt),
                ApprovalDecision.Rejected => new ApprovalRequestState.ApprovalRequestRejected(
                    pending.ApprovalRequestId,
                    pending.ReservationId,
                    pending.RoomId,
                    pending.RequesterId,
                    new List<Guid>(pending.ApproverIds),
                    recorded.ApproverId,
                    recorded.Comment,
                    recorded.DecidedAt,
                    pending.RequestComment,
                    pending.RequestedAt),
                _ => state
            },
            // Ignored: only a pending request can be decided
            ApprovalRequestState.ApprovalRequestEmpty
                or ApprovalRequestState.ApprovalRequestApproved
                or ApprovalRequestState.ApprovalRequestRejected
                or ApprovalRequestState.ApprovalRequestWithdrawn => state,
            _ => throw new InvalidOperationException($"Unknown approval request state {state.GetType().Name}")
        };
}
