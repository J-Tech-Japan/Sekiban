using Dapper;
using Dcb.EventSource.MaterializedViews;

namespace SekibanDcbDecider.ApiService.Views;

public sealed record RoomListItem
{
    public Guid RoomId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Capacity { get; init; }
    public string Location { get; init; } = string.Empty;
    public IReadOnlyList<string> Equipment { get; init; } = [];
    public bool RequiresApproval { get; init; }
    public bool IsActive { get; init; }
}

public sealed record ReservationListItem
{
    public Guid ReservationId { get; init; }
    public Guid RoomId { get; init; }
    public Guid OrganizerId { get; init; }
    public string OrganizerName { get; init; } = string.Empty;
    public DateTime StartTime { get; init; }
    public DateTime EndTime { get; init; }
    public string Purpose { get; init; } = string.Empty;
    public IReadOnlyList<string> SelectedEquipment { get; init; } = [];
    public string Status { get; init; } = string.Empty;
    public bool RequiresApproval { get; init; }
    public Guid? ApprovalRequestId { get; init; }
    public string? ApprovalRequestComment { get; init; }
    public string? ApprovalDecisionComment { get; init; }
}

public sealed record ApprovalInboxItem
{
    public Guid ApprovalRequestId { get; init; }
    public Guid ReservationId { get; init; }
    public Guid RoomId { get; init; }
    public string? RoomName { get; init; }
    public Guid RequesterId { get; init; }
    public string? RequestComment { get; init; }
    public Guid? OrganizerId { get; init; }
    public string? OrganizerName { get; init; }
    public string? Purpose { get; init; }
    public DateTime? StartTime { get; init; }
    public DateTime? EndTime { get; init; }
    public IReadOnlyList<Guid> ApproverIds { get; init; } = [];
    public DateTime RequestedAt { get; init; }
    public string Status { get; init; } = string.Empty;
    public DateTime? DecidedAt { get; init; }
    public string? DecisionComment { get; init; }
}

/// <summary>The lists of the meeting rooms, read from <see cref="MeetingRoomMvV1" />.</summary>
public static class MeetingRoomQueries
{
    public static async Task<IReadOnlyList<RoomListItem>> ListRoomsAsync(
        this OpenView view, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<RoomListItem>(new CommandDefinition(
            $"""
             SELECT room_id, name, capacity, location, equipment, requires_approval, is_active
             FROM {view.Table(MeetingRoomMvV1.RoomsLogicalTable)}
             //#if (sqlserver)
             ORDER BY name, CONVERT(CHAR(36), room_id)
             //#else
             ORDER BY name, room_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            paging,
            cancellationToken: cancellationToken))).AsList();

    public static async Task<IReadOnlyList<ReservationListItem>> ListReservationsAsync(
        this OpenView view, Guid? roomId, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<ReservationListItem>(new CommandDefinition(
            $"""
             SELECT reservation_id, room_id, organizer_id, organizer_name, start_time, end_time, purpose,
                    selected_equipment, status, requires_approval, approval_request_id, approval_request_comment,
                    approval_decision_comment
             FROM {view.Table(MeetingRoomMvV1.ReservationsLogicalTable)}
             {(roomId is null ? "" : "WHERE room_id = @RoomId")}
             //#if (sqlserver)
             ORDER BY start_time, CONVERT(CHAR(36), reservation_id)
             //#else
             ORDER BY start_time, reservation_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            new { RoomId = roomId, paging.Limit, paging.Offset },
            cancellationToken: cancellationToken))).AsList();

    /// <summary>One query joins the three tables. They belong to one view, so they always fit together.</summary>
    public static async Task<IReadOnlyList<ApprovalInboxItem>> ListApprovalRequestsAsync(
        this OpenView view, bool pendingOnly, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<ApprovalInboxItem>(new CommandDefinition(
            $"""
             SELECT a.approval_request_id, a.reservation_id, a.room_id, room.name AS room_name, a.requester_id,
                    a.request_comment, r.organizer_id, r.organizer_name, r.purpose, r.start_time, r.end_time,
                    a.approver_ids, a.requested_at, a.status, a.decided_at, a.decision_comment
             FROM {view.Table(MeetingRoomMvV1.ApprovalRequestsLogicalTable)} a
             LEFT JOIN {view.Table(MeetingRoomMvV1.ReservationsLogicalTable)} r ON r.reservation_id = a.reservation_id
             LEFT JOIN {view.Table(MeetingRoomMvV1.RoomsLogicalTable)} room ON room.room_id = a.room_id
             {(pendingOnly ? "WHERE a.status = 'Pending'" : "")}
             //#if (sqlserver)
             ORDER BY a.requested_at DESC, CONVERT(CHAR(36), a.approval_request_id)
             //#else
             ORDER BY a.requested_at DESC, a.approval_request_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            paging,
            cancellationToken: cancellationToken))).AsList();
}
