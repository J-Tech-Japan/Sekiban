using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;

namespace Dcb.EventSource.MeetingRoom.ApprovalRequest;

/// <summary>
///     Records an approval decision and moves the reservation in the same command.
///     Both the approval request and the reservation are read through the command context, so a
///     concurrent change to either (for example a cancellation) makes the write fail instead of
///     leaving a decision recorded against a reservation that can no longer follow it.
/// </summary>
internal static class ApprovalDecisionFlow
{
    internal static async Task<EventOrNone> DecideAsync(
        ICommandContext context,
        Guid approvalRequestId,
        Guid reservationId,
        Guid approverId,
        ApprovalDecision decision,
        string? comment)
    {
        var approvalTag = new ApprovalRequestTag(approvalRequestId);
        if (!await context.TagExistsAsync(approvalTag))
        {
            throw new CommandRejectedException($"ApprovalRequest {approvalRequestId} not found");
        }

        var approvalState = await context.GetStateAsync<ApprovalRequestProjector>(approvalTag);
        var pending = (approvalState.Payload as ApprovalRequestState ?? ApprovalRequestState.Empty) switch
        {
            ApprovalRequestState.ApprovalRequestPending value => value,
            ApprovalRequestState.ApprovalRequestEmpty
                or ApprovalRequestState.ApprovalRequestApproved
                or ApprovalRequestState.ApprovalRequestRejected
                or ApprovalRequestState.ApprovalRequestWithdrawn =>
                throw new CommandRejectedException($"ApprovalRequest {approvalRequestId} is not pending")
        };

        if (pending.ReservationId != reservationId)
        {
            throw new CommandRejectedException($"Reservation {reservationId} does not match approval request");
        }

        ApprovalDecisionRecordedDecider.Validate(pending, approverId);

        var reservationTag = new ReservationTag(reservationId);
        if (!await context.TagExistsAsync(reservationTag))
        {
            throw new CommandRejectedException($"Reservation {reservationId} not found");
        }

        var reservationStateTyped = await context.GetStateAsync<ReservationProjector>(reservationTag);
        var reservationState = reservationStateTyped.Payload as ReservationState ?? ReservationState.Empty;
        var held = reservationState switch
        {
            ReservationState.ReservationHeld { RequiresApproval: true } value => value,
            ReservationState.ReservationEmpty
                or ReservationState.ReservationDraft
                or ReservationState.ReservationHeld
                or ReservationState.ReservationConfirmed
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected =>
                throw new CommandRejectedException($"Reservation {reservationId} is not awaiting approval (state: {reservationState.GetType().Name})")
        };

        if (held.ApprovalRequestId != approvalRequestId)
        {
            throw new CommandRejectedException(
                $"Approval request {approvalRequestId} does not belong to reservation {reservationId}");
        }

        var nowUtc = DateTime.UtcNow;

        // Build the reservation transition first: a confirmation can still fail on a schedule conflict,
        // and then nothing is written.
        EventPayloadWithTags transition;
        switch (decision)
        {
            case ApprovalDecision.Approved:
                ReservationConfirmedDecider.Validate(held, nowUtc);
                transition = await ReservationTransitions.ConfirmHeldAsync(context, held, comment, nowUtc);
                break;
            case ApprovalDecision.Rejected:
                ReservationRejectedDecider.Validate(held);
                transition = ReservationTransitions.RejectHeld(
                    held, approvalRequestId, string.IsNullOrWhiteSpace(comment) ? "Rejected" : comment);
                break;
            default:
                throw new CommandRejectedException($"Unknown approval decision {decision}");
        }

        await context.AppendEvent(pending.Decide(approverId, decision, comment, nowUtc).GetEventWithTags());
        return await context.AppendEvent(transition);
    }
}
