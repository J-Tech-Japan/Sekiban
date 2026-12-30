using Dcb.MeetingRoomModels.Events.ApprovalRequest;
namespace Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;

/// <summary>
///     Decider for ApprovalFlowStarted event
/// </summary>
public static class ApprovalFlowStartedDecider
{
    /// <summary>
    ///     Start an approval flow. Possible only while the request does not exist.
    /// </summary>
    public static ApprovalFlowStarted Start(
        this ApprovalRequestState.ApprovalRequestEmpty _,
        Guid approvalRequestId,
        Guid reservationId,
        Guid roomId,
        Guid requesterId,
        List<Guid> approverIds,
        DateTime requestedAt,
        string? requestComment) =>
        new(approvalRequestId, reservationId, roomId, requesterId, approverIds, requestedAt, requestComment);

    /// <summary>
    ///     Create a new ApprovalRequestPending from ApprovalFlowStarted event
    /// </summary>
    public static ApprovalRequestState.ApprovalRequestPending Create(ApprovalFlowStarted started) =>
        new(
            started.ApprovalRequestId,
            started.ReservationId,
            started.RoomId,
            started.RequesterId,
            started.ApproverIds,
            started.RequestedAt,
            started.RequestComment);

    /// <summary>
    ///     Apply ApprovalFlowStarted event to ApprovalRequestState
    /// </summary>
    public static ApprovalRequestState Evolve(this ApprovalRequestState state, ApprovalFlowStarted started) =>
        state switch
        {
            ApprovalRequestState.ApprovalRequestEmpty => Create(started),
            // Ignored: the request already exists
            ApprovalRequestState.ApprovalRequestPending
                or ApprovalRequestState.ApprovalRequestApproved
                or ApprovalRequestState.ApprovalRequestRejected
                or ApprovalRequestState.ApprovalRequestWithdrawn => state,
            _ => throw new InvalidOperationException($"Unknown approval request state {state.GetType().Name}")
        };
}
