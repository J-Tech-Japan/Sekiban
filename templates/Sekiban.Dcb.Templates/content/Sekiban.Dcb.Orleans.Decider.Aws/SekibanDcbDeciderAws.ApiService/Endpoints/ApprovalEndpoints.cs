using System.Text.Json.Serialization;
using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.MeetingRoom.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.Tags;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;
using SekibanDcbDeciderAws.ApiService.Users;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class ApprovalEndpoints
{
    public static void MapApprovalEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/approvals")
            .WithTags("MeetingRoom - Approvals");

        group.MapGet("/", GetApprovalInboxAsync)
            .WithName("GetApprovalInbox");

        group.MapPost("/{approvalRequestId:guid}/decision", RecordApprovalDecisionAsync)
            .WithName("RecordApprovalDecision");
    }

    private static async Task<IResult> GetApprovalInboxAsync(
        [FromQuery] bool? pendingOnly,
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] MeetingRoomMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListApprovalRequestsAsync(pendingOnly ?? true, Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> RecordApprovalDecisionAsync(
        Guid approvalRequestId,
        [FromBody] ApprovalDecisionRequest request,
        Administrator administrator,
        [FromServices] ISekibanExecutor executor)
    {
        // Only used to find the reservation; the command re-checks the approval request and the
        // reservation inside its own consistency boundary.
        var tag = new ApprovalRequestTag(approvalRequestId);
        var approvalState = await executor.GetTagStateAsync(new TagStateId(tag, nameof(ApprovalRequestProjector)));
        if (approvalState.Payload is not ApprovalRequestState.ApprovalRequestPending pending)
        {
            return Results.BadRequest("Approval request is not pending");
        }

        // Records the decision and confirms or rejects the reservation in one command.
        var result = await executor.ExecuteAsync(new RecordApprovalDecision
        {
            ApprovalRequestId = approvalRequestId,
            ReservationId = pending.ReservationId,
            ApproverId = administrator.UserId,
            Decision = request.Decision,
            Comment = request.Comment
        }, CancellationToken.None);

        return Results.Ok(new
        {
            success = true,
            approvalRequestId,
            reservationId = pending.ReservationId,
            decision = request.Decision.ToString(),
            sortableUniqueId = result.SortableUniqueId,
            // Same write as the decision; kept for clients that read this field.
            reservationSortableUniqueId = result.SortableUniqueId
        });
    }
}

public record ApprovalDecisionRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ApprovalDecision Decision,
    string? Comment);
