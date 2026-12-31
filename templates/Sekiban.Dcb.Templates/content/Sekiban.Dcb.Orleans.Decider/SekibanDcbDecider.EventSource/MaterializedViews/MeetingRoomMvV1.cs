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
///     applies to, and in every other state the event is ignored. Names are ordered by character code.
//#if (sqlserver)
///     The statements need no lock hints: the library locks the registry rows of the view before it applies an event,
///     so only one instance at a time changes these tables. A list is stored as JSON text.
//#endif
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
             //#if (sqlserver)
             IF OBJECT_ID(N'{Rooms.PhysicalName}', N'U') IS NULL
             CREATE TABLE {Rooms.PhysicalName} (
                 room_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                 name NVARCHAR(MAX) COLLATE Latin1_General_BIN2 NOT NULL,
                 capacity INT NOT NULL,
                 location NVARCHAR(MAX) NOT NULL,
                 equipment NVARCHAR(MAX) NOT NULL,
                 requires_approval BIT NOT NULL,
                 is_active BIT NOT NULL,
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL
             );
             //#else
             CREATE TABLE IF NOT EXISTS {Rooms.PhysicalName} (
                 room_id UUID PRIMARY KEY,
                 name TEXT COLLATE "C" NOT NULL,
                 capacity INT NOT NULL,
                 location TEXT NOT NULL,
                 equipment TEXT[] NOT NULL,
                 requires_approval BOOLEAN NOT NULL,
                 is_active BOOLEAN NOT NULL,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             //#if (sqlserver)
             IF OBJECT_ID(N'{Reservations.PhysicalName}', N'U') IS NULL
             CREATE TABLE {Reservations.PhysicalName} (
                 reservation_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                 room_id UNIQUEIDENTIFIER NOT NULL,
                 organizer_id UNIQUEIDENTIFIER NOT NULL,
                 organizer_name NVARCHAR(MAX) NOT NULL,
                 start_time DATETIME2(6) NOT NULL,
                 end_time DATETIME2(6) NOT NULL,
                 purpose NVARCHAR(MAX) NOT NULL,
                 selected_equipment NVARCHAR(MAX) NOT NULL,
                 status NVARCHAR(32) NOT NULL,
                 requires_approval BIT NOT NULL,
                 approval_request_id UNIQUEIDENTIFIER NULL,
                 approval_request_comment NVARCHAR(MAX) NULL,
                 approval_decision_comment NVARCHAR(MAX) NULL,
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                 INDEX idx_room_start (room_id, start_time)
             );
             //#else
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
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#if (postgres)

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {MvNames.Index(Reservations.PhysicalName, "room_start")}
             ON {Reservations.PhysicalName} (room_id, start_time);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#endif

        await ctx.ExecuteAsync(
            $"""
             //#if (sqlserver)
             IF OBJECT_ID(N'{ApprovalRequests.PhysicalName}', N'U') IS NULL
             CREATE TABLE {ApprovalRequests.PhysicalName} (
                 approval_request_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                 reservation_id UNIQUEIDENTIFIER NOT NULL,
                 room_id UNIQUEIDENTIFIER NOT NULL,
                 requester_id UNIQUEIDENTIFIER NOT NULL,
                 approver_ids NVARCHAR(MAX) NOT NULL,
                 request_comment NVARCHAR(MAX) NULL,
                 requested_at DATETIME2(6) NOT NULL,
                 status NVARCHAR(32) NOT NULL,
                 decided_at DATETIME2(6) NULL,
                 decision_comment NVARCHAR(MAX) NULL,
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                 INDEX idx_status (status, requested_at DESC)
             );
             //#else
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
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#if (postgres)

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {MvNames.Index(ApprovalRequests.PhysicalName, "status")}
             ON {ApprovalRequests.PhysicalName} (status, requested_at DESC);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#endif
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
             //#if (sqlserver)
             SELECT @RoomId, @Name, @Capacity, @Location, @Equipment, @RequiresApproval, 1, @Position
             WHERE NOT EXISTS (SELECT 1 FROM {Rooms.PhysicalName} WHERE room_id = @RoomId);
             //#else
             VALUES
                 (@RoomId, @Name, @Capacity, @Location, {TextArray("@Equipment")}, @RequiresApproval, TRUE, @Position)
             ON CONFLICT (room_id) DO NOTHING;
             //#endif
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
             SET name = @Name, capacity = @Capacity, location = @Location,
                 //#if (sqlserver)
                 equipment = @Equipment,
                 //#else
                 equipment = {TextArray("@Equipment")},
                 //#endif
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
             //#if (sqlserver)
             SELECT @ReservationId, @RoomId, @OrganizerId, @OrganizerName, @StartTime, @EndTime, @Purpose,
                    @SelectedEquipment, 'Draft', 0, @Position
             WHERE NOT EXISTS (SELECT 1 FROM {Reservations.PhysicalName} WHERE reservation_id = @ReservationId);
             //#else
             VALUES
                 (@ReservationId, @RoomId, @OrganizerId, @OrganizerName, @StartTime, @EndTime, @Purpose,
                  {TextArray("@SelectedEquipment")}, 'Draft', FALSE, @Position)
             ON CONFLICT (reservation_id) DO NOTHING;
             //#endif
             """,
            new
            {
                created.ReservationId, created.RoomId, created.OrganizerId, created.OrganizerName,
                StartTime = MvTime.Utc(created.StartTime), EndTime = MvTime.Utc(created.EndTime), created.Purpose,
                SelectedEquipment = Json(created.SelectedEquipment ?? []), Position = position
            });

    private MvSqlStatement Apply(ReservationHoldCommitted committed, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET room_id = @RoomId, organizer_id = @OrganizerId, organizer_name = @OrganizerName,
                 start_time = @StartTime, end_time = @EndTime, purpose = @Purpose,
                 //#if (sqlserver)
                 selected_equipment = @SelectedEquipment,
                 //#else
                 selected_equipment = {TextArray("@SelectedEquipment")},
                 //#endif
                 status = 'Held', requires_approval = @RequiresApproval, approval_request_id = @ApprovalRequestId,
                 approval_request_comment = @ApprovalRequestComment, _last_sortable_unique_id = @Position
             WHERE reservation_id = @ReservationId AND status = 'Draft' AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                committed.ReservationId, committed.RoomId, committed.OrganizerId, committed.OrganizerName,
                StartTime = MvTime.Utc(committed.StartTime), EndTime = MvTime.Utc(committed.EndTime), committed.Purpose,
                SelectedEquipment = Json(committed.SelectedEquipment ?? []), committed.RequiresApproval,
                committed.ApprovalRequestId, committed.ApprovalRequestComment, Position = position
            });

    private MvSqlStatement Apply(ReservationConfirmed confirmed, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET status = 'Confirmed',
                 //#if (sqlserver)
                 requires_approval = CASE WHEN approval_request_id IS NULL THEN 0 ELSE 1 END,
                 //#else
                 requires_approval = approval_request_id IS NOT NULL,
                 //#endif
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
                rescheduled.ReservationId, StartTime = MvTime.Utc(rescheduled.StartTime), EndTime = MvTime.Utc(rescheduled.EndTime),
                Position = position
            });

    private MvSqlStatement Apply(ReservationCancelled cancelled, string position) =>
        new(
            $"""
             UPDATE {Reservations.PhysicalName}
             SET status = 'Cancelled',
                 //#if (sqlserver)
                 requires_approval = 0,
                 //#else
                 requires_approval = FALSE,
                 //#endif
                 approval_request_id = NULL, approval_decision_comment = @Reason, _last_sortable_unique_id = @Position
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
             WHERE reservation_id = @ReservationId AND status = 'Held'
               //#if (sqlserver)
               AND requires_approval = 1
               //#else
               AND requires_approval
               //#endif
               AND _last_sortable_unique_id < @Position;
             """,
            new { rejected.ReservationId, rejected.ApprovalRequestId, rejected.Reason, Position = position });

    private MvSqlStatement Apply(ApprovalFlowStarted started, string position) =>
        new(
            $"""
             INSERT INTO {ApprovalRequests.PhysicalName}
                 (approval_request_id, reservation_id, room_id, requester_id, approver_ids, request_comment,
                  requested_at, status, _last_sortable_unique_id)
             //#if (sqlserver)
             SELECT @ApprovalRequestId, @ReservationId, @RoomId, @RequesterId, @ApproverIds,
                    @RequestComment, @RequestedAt, 'Pending', @Position
             WHERE NOT EXISTS (SELECT 1 FROM {ApprovalRequests.PhysicalName} WHERE approval_request_id = @ApprovalRequestId);
             //#else
             VALUES
                 (@ApprovalRequestId, @ReservationId, @RoomId, @RequesterId, {TextArray("@ApproverIds")}::uuid[],
                  @RequestComment, @RequestedAt, 'Pending', @Position)
             ON CONFLICT (approval_request_id) DO NOTHING;
             //#endif
             """,
            new
            {
                started.ApprovalRequestId, started.ReservationId, started.RoomId, started.RequesterId,
                ApproverIds = Json(started.ApproverIds), started.RequestComment,
                RequestedAt = MvTime.Utc(started.RequestedAt), Position = position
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
                ApprovalRequestId = approvalRequestId, Status = status, DecidedAt = MvTime.Utc(closedAt), Comment = comment,
                Position = position
            });

    // Parameters of a view are single values, so a list travels as JSON.
    private static string Json<T>(List<T> values) => JsonSerializer.Serialize(values);
    //#if (postgres)

    private static string TextArray(string parameter) => $"ARRAY(SELECT jsonb_array_elements_text({parameter}::jsonb))";
    //#endif
}
