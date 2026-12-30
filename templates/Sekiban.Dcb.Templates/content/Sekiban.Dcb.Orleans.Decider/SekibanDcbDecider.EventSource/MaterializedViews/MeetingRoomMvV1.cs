using System.Text.Json;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.Events.Room;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;

namespace Dcb.EventSource.MaterializedViews;

/// <summary>
///     Rooms, reservations and approval requests. They are tables of one view, so a query can join them and always
///     sees all three at the same event. The updates follow the deciders: each one names the state that the event
///     applies to, and in every other state the event is ignored.
/// </summary>
public sealed class MeetingRoomMvV1 : IMaterializedViewProjector
{
    public const string RoomsLogicalTable = "rooms";
    public const string ReservationsLogicalTable = "reservations";
    public const string ApprovalRequestsLogicalTable = "approval_requests";

    public string ViewName => "MeetingRoom";
    public int ViewVersion => 1;

    public MvTable Rooms { get; private set; } = default!;
    public MvTable Reservations { get; private set; } = default!;
    public MvTable ApprovalRequests { get; private set; } = default!;

    public async Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
    {
        Rooms = ctx.RegisterTable(RoomsLogicalTable);
        Reservations = ctx.RegisterTable(ReservationsLogicalTable);
        ApprovalRequests = ctx.RegisterTable(ApprovalRequestsLogicalTable);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {Rooms.PhysicalName} (
                 room_id UUID PRIMARY KEY,
                 name TEXT NOT NULL,
                 capacity INT NOT NULL,
                 location TEXT NOT NULL,
                 equipment TEXT[] NOT NULL,
                 requires_approval BOOLEAN NOT NULL,
                 is_active BOOLEAN NOT NULL,
                 _last_sortable_unique_id TEXT NOT NULL
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {Reservations.PhysicalName} (
                 reservation_id UUID PRIMARY KEY,
                 room_id UUID NOT NULL,
                 organizer_id UUID NOT NULL,
                 organizer_name TEXT NOT NULL,
                 start_time TIMESTAMPTZ NOT NULL,
                 end_time TIMESTAMPTZ NOT NULL,
                 purpose TEXT NOT NULL,
                 selected_equipment TEXT[] NOT NULL,
                 status TEXT NOT NULL,
                 requires_approval BOOLEAN NOT NULL,
                 approval_request_id UUID NULL,
                 approval_request_comment TEXT NULL,
                 approval_decision_comment TEXT NULL,
                 _last_sortable_unique_id TEXT NOT NULL
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {MvNames.Index(Reservations.PhysicalName, "room_start")}
             ON {Reservations.PhysicalName} (room_id, start_time);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {ApprovalRequests.PhysicalName} (
                 approval_request_id UUID PRIMARY KEY,
                 reservation_id UUID NOT NULL,
                 room_id UUID NOT NULL,
                 requester_id UUID NOT NULL,
                 approver_ids UUID[] NOT NULL,
                 request_comment TEXT NULL,
                 requested_at TIMESTAMPTZ NOT NULL,
                 status TEXT NOT NULL,
                 decided_at TIMESTAMPTZ NULL,
                 decision_comment TEXT NULL,
                 _last_sortable_unique_id TEXT NOT NULL
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {MvNames.Index(ApprovalRequests.PhysicalName, "status")}
             ON {ApprovalRequests.PhysicalName} (status, requested_at DESC);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
        Event ev,
        IMvApplyContext ctx,
        CancellationToken cancellationToken = default)
    {
        var position = ctx.CurrentSortableUniqueId;
        return Task.FromResult<IReadOnlyList<MvSqlStatement>>(ev.Payload switch
        {
            RoomCreated created => [Apply(created, position)],
            RoomUpdated updated => [Apply(updated, position)],
            RoomDeactivated deactivated => [SetActive(deactivated.RoomId, false, position)],
            RoomReactivated reactivated => [SetActive(reactivated.RoomId, true, position)],
            ReservationDraftCreated created => [Apply(created, position)],
            ReservationHoldCommitted committed => [Apply(committed, position)],
            ReservationConfirmed confirmed => [Apply(confirmed, position)],
            ReservationRescheduled rescheduled => [Apply(rescheduled, position)],
            ReservationCancelled cancelled => [Apply(cancelled, position)],
            ReservationRejected rejected => [Apply(rejected, position)],
            ApprovalFlowStarted started => [Apply(started, position)],
            ApprovalDecisionRecorded recorded => [Close(
                recorded.ApprovalRequestId, recorded.Decision.ToString(), recorded.Comment, recorded.DecidedAt, position)],
            // The reservation was cancelled before a decision
            ApprovalRequestWithdrawn withdrawn => [Close(
                withdrawn.ApprovalRequestId, "Cancelled", withdrawn.Reason, withdrawn.WithdrawnAt, position)],
            _ => []
        });
    }

    private MvSqlStatement Apply(RoomCreated created, string position) =>
        new(
            $"""
             INSERT INTO {Rooms.PhysicalName}
                 (room_id, name, capacity, location, equipment, requires_approval, is_active, _last_sortable_unique_id)
             VALUES
                 (@RoomId, @Name, @Capacity, @Location, {TextArray("@Equipment")}, @RequiresApproval, TRUE, @Position)
             ON CONFLICT (room_id) DO NOTHING;
             """,
            new
            {
                created.RoomId, created.Name, created.Capacity, created.Location,
                Equipment = Json(created.Equipment), created.RequiresApproval, Position = position
            });

    private MvSqlStatement Apply(RoomUpdated updated, string position) =>
        new(
            $"""
             UPDATE {Rooms.PhysicalName}
             SET name = @Name, capacity = @Capacity, location = @Location, equipment = {TextArray("@Equipment")},
                 requires_approval = @RequiresApproval, _last_sortable_unique_id = @Position
             WHERE room_id = @RoomId AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                updated.RoomId, updated.Name, updated.Capacity, updated.Location,
                Equipment = Json(updated.Equipment), updated.RequiresApproval, Position = position
            });

    private MvSqlStatement SetActive(Guid roomId, bool isActive, string position) =>
        new(
            $"""
             UPDATE {Rooms.PhysicalName}
             SET is_active = @IsActive, _last_sortable_unique_id = @Position
             WHERE room_id = @RoomId AND _last_sortable_unique_id < @Position;
             """,
            new { RoomId = roomId, IsActive = isActive, Position = position });

    private MvSqlStatement Apply(ReservationDraftCreated created, string position) =>
        new(
            $"""
             INSERT INTO {Reservations.PhysicalName}
                 (reservation_id, room_id, organizer_id, organizer_name, start_time, end_time, purpose,
                  selected_equipment, status, requires_approval, _last_sortable_unique_id)
             VALUES
                 (@ReservationId, @RoomId, @OrganizerId, @OrganizerName, @StartTime, @EndTime, @Purpose,
                  {TextArray("@SelectedEquipment")}, 'Draft', FALSE, @Position)
             ON CONFLICT (reservation_id) DO NOTHING;
             """,
            new
            {
                created.ReservationId, created.RoomId, created.OrganizerId, created.OrganizerName,
                StartTime = Utc(created.StartTime), EndTime = Utc(created.EndTime), created.Purpose,
                SelectedEquipment = Json(created.SelectedEquipment ?? []), Position = position
            });

    private MvSqlStatement Apply(ReservationHoldCommitted committed, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET room_id = @RoomId, organizer_id = @OrganizerId, organizer_name = @OrganizerName,
                 start_time = @StartTime, end_time = @EndTime, purpose = @Purpose,
                 selected_equipment = {TextArray("@SelectedEquipment")}, status = 'Held',
                 requires_approval = @RequiresApproval, approval_request_id = @ApprovalRequestId,
                 approval_request_comment = @ApprovalRequestComment, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status = 'Draft' AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                committed.ReservationId, committed.RoomId, committed.OrganizerId, committed.OrganizerName,
                StartTime = Utc(committed.StartTime), EndTime = Utc(committed.EndTime), committed.Purpose,
                SelectedEquipment = Json(committed.SelectedEquipment ?? []), committed.RequiresApproval,
                committed.ApprovalRequestId, committed.ApprovalRequestComment, Position = position
            });

    private MvSqlStatement Apply(ReservationConfirmed confirmed, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET status = 'Confirmed', requires_approval = approval_request_id IS NOT NULL,
                 approval_decision_comment = @Comment, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status = 'Held' AND _last_sortable_unique_id < @Position;
             """,
            new { confirmed.ReservationId, Comment = confirmed.ApprovalDecisionComment, Position = position });

    private MvSqlStatement Apply(ReservationRescheduled rescheduled, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET start_time = @StartTime, end_time = @EndTime, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status = 'Confirmed' AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                rescheduled.ReservationId, StartTime = Utc(rescheduled.StartTime), EndTime = Utc(rescheduled.EndTime),
                Position = position
            });

    private MvSqlStatement Apply(ReservationCancelled cancelled, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET status = 'Cancelled', requires_approval = FALSE, approval_request_id = NULL,
                 approval_decision_comment = @Reason, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status IN ('Draft', 'Held', 'Confirmed')
               AND _last_sortable_unique_id < @Position;
             """,
            new { cancelled.ReservationId, cancelled.Reason, Position = position });

    private MvSqlStatement Apply(ReservationRejected rejected, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET status = 'Rejected', approval_request_id = @ApprovalRequestId,
                 approval_decision_comment = @Reason, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status = 'Held' AND requires_approval
               AND _last_sortable_unique_id < @Position;
             """,
            new { rejected.ReservationId, rejected.ApprovalRequestId, rejected.Reason, Position = position });

    private MvSqlStatement Apply(ApprovalFlowStarted started, string position) =>
        new(
            $"""
             INSERT INTO {ApprovalRequests.PhysicalName}
                 (approval_request_id, reservation_id, room_id, requester_id, approver_ids, request_comment,
                  requested_at, status, _last_sortable_unique_id)
             VALUES
                 (@ApprovalRequestId, @ReservationId, @RoomId, @RequesterId, {TextArray("@ApproverIds")}::uuid[],
                  @RequestComment, @RequestedAt, 'Pending', @Position)
             ON CONFLICT (approval_request_id) DO NOTHING;
             """,
            new
            {
                started.ApprovalRequestId, started.ReservationId, started.RoomId, started.RequesterId,
                ApproverIds = Json(started.ApproverIds), started.RequestComment,
                RequestedAt = Utc(started.RequestedAt), Position = position
            });

    private MvSqlStatement Close(Guid approvalRequestId, string status, string? comment, DateTime closedAt, string position) =>
        new(
            $"""
             UPDATE {ApprovalRequests.PhysicalName}
             SET status = @Status, decided_at = @DecidedAt, decision_comment = @Comment, _last_sortable_unique_id = @Position
             WHERE approval_request_id = @ApprovalRequestId AND status = 'Pending' AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                ApprovalRequestId = approvalRequestId, Status = status, DecidedAt = Utc(closedAt), Comment = comment,
                Position = position
            });

    // Parameters of a view are single values, so a list travels as JSON.
    private static string Json<T>(List<T> values) => JsonSerializer.Serialize(values);

    private static string TextArray(string parameter) => $"ARRAY(SELECT jsonb_array_elements_text({parameter}::jsonb))";

    // The template stores UTC times. A time that arrived without an offset is taken as UTC, not as local time.
    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
}
