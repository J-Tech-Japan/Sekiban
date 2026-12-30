using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.MeetingRoom.ApprovalRequest;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.EventSource.MeetingRoom.Room;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.Events.Room;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Room;
using NUnit.Framework;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using SekibanDcbDeciderAws.ApiService.Views;
using System.Text.Json;
using static SekibanDcbDeciderAws.Unit.TransitionTable;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>
///     The view of the meeting rooms must say the same as the states that the commands use. The reservation and
///     approval events come from <c>formal/transitions.json</c>: every event is applied in every state.
/// </summary>
[Category("Docker")]
public class MeetingRoomViewTests
{
    private static readonly Paging All = new(10_000, 0);
    private static readonly DateTime Start = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid RoomId = Guid.CreateVersion7();
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly Guid AdminId = Guid.CreateVersion7();

    [Test]
    public async Task ReservationRowIsTheReservationState()
    {
        var histories = Histories("reservationEvents", Events);
        await using var view = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        var expected = histories
            .Select(history => ToListItem(Fold(history.Events, ReservationProjector.Project)))
            .OfType<ReservationListItem>()
            .ToDictionary(item => item.ReservationId, Json);
        // Only a reservation that does not exist has no row
        Assert.That(expected, Has.Count.EqualTo(histories.Count(history => history.Next != "Empty")));

        await AssertRowsAsync();
        await view.ApplyEverythingAgainAsync();
        await AssertRowsAsync();
        await using var rebuilt = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        Assert.That(await RowsAsync(rebuilt), Is.EqualTo(await RowsAsync(view)));

        async Task AssertRowsAsync() => Assert.That(
            (await RowsAsync(view)).ToDictionary(item => item.Id, item => item.Json), Is.EqualTo(expected));

        static async Task<List<(Guid Id, string Json)>> RowsAsync(ViewUnderTest<MeetingRoomMvV1> source)
        {
            await using var open = await source.OpenAsync();
            return (await open.ListReservationsAsync(null, All, default)).Select(item => (item.ReservationId, Json(item))).ToList();
        }
    }

    [Test]
    public async Task ApprovalRowIsTheApprovalRequestState()
    {
        var histories = Histories("approvalEvents", Events);
        await using var view = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        var expected = histories
            .Select(history => ToRow(Fold(history.Events, ApprovalRequestProjector.Project)))
            .Where(row => row is not null)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.That(expected, Has.Count.EqualTo(histories.Count(history => history.Next != "Empty")));

        Assert.That(await RowsAsync(view), Is.EqualTo(expected));
        await view.ApplyEverythingAgainAsync();
        Assert.That(await RowsAsync(view), Is.EqualTo(expected));
        await using var rebuilt = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        Assert.That(await RowsAsync(rebuilt), Is.EqualTo(expected));

        static async Task<List<string>> RowsAsync(ViewUnderTest<MeetingRoomMvV1> source)
        {
            await using var open = await source.OpenAsync();
            return (await open.ListApprovalRequestsAsync(false, All, default))
                .Select(item => Json(new
                {
                    item.ApprovalRequestId, item.ReservationId, item.RoomId, item.RequesterId, item.ApproverIds,
                    item.RequestedAt, item.RequestComment, item.Status, item.DecidedAt, item.DecisionComment
                }))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
    }

    [Test]
    public async Task RoomRowIsTheRoomState()
    {
        IEventPayload created = new RoomCreated(RoomId, "Room", 4, "1F", ["Projector", "It's \"new\""], false);
        IEventPayload[] later =
        [
            new RoomUpdated(RoomId, "Board", 8, "2F", [], true),
            new RoomDeactivated(RoomId, null, Start),
            new RoomReactivated(RoomId, null, Start)
        ];
        AssertCovers(EventTypesNextTo(typeof(RoomCreated)), [created, .. later]);
        for (var count = 0; count <= later.Length; count++)
        {
            IEventPayload[] events = [created, .. later.Take(count)];
            var state = (RoomState)Fold(events, RoomProjector.Project);
            await using var view = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(events);
            await AssertRowAsync();
            await view.ApplyEverythingAgainAsync();
            await AssertRowAsync();

            async Task AssertRowAsync()
            {
                await using var open = await view.OpenAsync();
                var row = (await open.ListRoomsAsync(All, default)).Single();
                Assert.That(Json(row), Is.EqualTo(Json(new RoomListItem
                {
                    RoomId = state.RoomId, Name = state.Name, Capacity = state.Capacity, Location = state.Location,
                    Equipment = [.. state.Equipment], RequiresApproval = state.RequiresApproval, IsActive = state.IsActive
                })));
            }
        }
    }

    [Test]
    public async Task InboxJoinsTheReservationAndTheRoom()
    {
        var (first, second) = (Ids.New(), Ids.New());
        await using var view = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            new RoomCreated(RoomId, "Board", 8, "2F", [], true),
            Events(first)["ReservationDraftCreated"], Events(first)["ReservationHoldCommitted:RequiresApproval"],
            Events(first)["ApprovalFlowStarted"], Events(first)["ApprovalDecisionRecorded:Rejected"],
            Events(second)["ReservationDraftCreated"], Events(second)["ReservationHoldCommitted:RequiresApproval"],
            Events(second)["ApprovalFlowStarted"]
        ]);
        await using var open = await view.OpenAsync();

        var pending = (await open.ListApprovalRequestsAsync(true, All, default)).Single();
        Assert.That(
            (pending.ApprovalRequestId, pending.Status, pending.RoomName, pending.OrganizerName, pending.Purpose, pending.StartTime),
            Is.EqualTo((second.Approval, "Pending", "Board", "Alice", "Sync", Start)));
        Assert.That(await open.ListApprovalRequestsAsync(false, All, default), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ReservationsOfARoomArePagedByStartTime()
    {
        var otherRoom = Guid.CreateVersion7();
        var hours = new[] { 5, 1, 4, 2, 3 };
        await using var view = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            .. hours.Select(hour => new ReservationDraftCreated(Guid.CreateVersion7(), RoomId, UserId, "Alice",
                Start.AddHours(hour), Start.AddHours(hour + 1), "Sync")),
            new ReservationDraftCreated(Guid.CreateVersion7(), otherRoom, UserId, "Alice", Start, Start.AddHours(1), "Sync")
        ]);
        await using var open = await view.OpenAsync();

        Assert.That((await open.ListReservationsAsync(RoomId, Paging.From(2, 2), default)).Select(item => item.StartTime),
            Is.EqualTo(new[] { Start.AddHours(3), Start.AddHours(4) }));
        Assert.That((await open.ListReservationsAsync(null, Paging.From(null, null), default)).First().RoomId, Is.EqualTo(otherRoom));
    }

    [Test]
    public void TheEventsAreThoseOfTheTable() => Assert.That(
        Events(Ids.New()).Keys,
        Is.EquivalentTo(NamesIn(Root.GetProperty("reservationEvents").GetProperty("Empty"))));

    private sealed record Ids(Guid Reservation, Guid Approval)
    {
        public static Ids New() => new(Guid.CreateVersion7(), Guid.CreateVersion7());
    }

    private static List<History> Histories(string section, Func<Ids, Dictionary<string, IEventPayload>> events) =>
        TransitionTable.Histories(section, () => events(Ids.New()));

    // The names that the Lean model uses
    private static Dictionary<string, IEventPayload> Events(Ids ids) => new()
    {
        ["ReservationDraftCreated"] = new ReservationDraftCreated(
            ids.Reservation, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync", ["Projector"]),
        ["ReservationHoldCommitted"] = new ReservationHoldCommitted(
            ids.Reservation, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync", false, null, null, ["Projector"]),
        ["ReservationHoldCommitted:RequiresApproval"] = new ReservationHoldCommitted(
            ids.Reservation, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync", true, ids.Approval, "Please", ["Projector"]),
        ["ReservationConfirmed"] = new ReservationConfirmed(
            ids.Reservation, RoomId, UserId, Start, Start.AddHours(1), "Sync", Start, "Fine"),
        ["ReservationCancelled"] = new ReservationCancelled(
            ids.Reservation, RoomId, Start, Start.AddHours(1), "No longer needed", Start),
        ["ReservationRejected"] = new ReservationRejected(ids.Reservation, RoomId, ids.Approval, "Not available", Start),
        ["ReservationRescheduled"] = new ReservationRescheduled(
            ids.Reservation, RoomId, UserId, Start, Start.AddHours(1), Start.AddHours(2), Start.AddHours(3), "Sync", Start),
        ["ApprovalFlowStarted"] = new ApprovalFlowStarted(
            ids.Approval, ids.Reservation, RoomId, UserId, [AdminId], Start, "Please"),
        ["ApprovalDecisionRecorded:Approved"] = new ApprovalDecisionRecorded(
            ids.Approval, ids.Reservation, AdminId, ApprovalDecision.Approved, "Fine", Start.AddMinutes(5)),
        ["ApprovalDecisionRecorded:Rejected"] = new ApprovalDecisionRecorded(
            ids.Approval, ids.Reservation, AdminId, ApprovalDecision.Rejected, "Not available", Start.AddMinutes(5)),
        ["ApprovalRequestWithdrawn"] = new ApprovalRequestWithdrawn(
            ids.Approval, ids.Reservation, "No longer needed", Start.AddMinutes(5))
    };

    private static ReservationListItem? ToListItem(ITagStatePayload state) => state switch
    {
        ReservationState.ReservationDraft s => Item(s.ReservationId, s.RoomId, s.OrganizerId, s.OrganizerName, s.StartTime,
            s.EndTime, s.Purpose, s.SelectedEquipment, "Draft", false, null, null, null),
        ReservationState.ReservationHeld s => Item(s.ReservationId, s.RoomId, s.OrganizerId, s.OrganizerName, s.StartTime,
            s.EndTime, s.Purpose, s.SelectedEquipment, "Held", s.RequiresApproval, s.ApprovalRequestId, s.ApprovalRequestComment, null),
        ReservationState.ReservationConfirmed s => Item(s.ReservationId, s.RoomId, s.OrganizerId, s.OrganizerName, s.StartTime,
            s.EndTime, s.Purpose, s.SelectedEquipment, "Confirmed", s.ApprovalRequestId is not null, s.ApprovalRequestId,
            s.ApprovalRequestComment, s.ApprovalDecisionComment),
        ReservationState.ReservationCancelled s => Item(s.ReservationId, s.RoomId, s.OrganizerId, s.OrganizerName, s.StartTime,
            s.EndTime, s.Purpose, s.SelectedEquipment, "Cancelled", false, null, s.ApprovalRequestComment, s.Reason),
        ReservationState.ReservationRejected s => Item(s.ReservationId, s.RoomId, s.OrganizerId, s.OrganizerName, s.StartTime,
            s.EndTime, s.Purpose, s.SelectedEquipment, "Rejected", true, s.ApprovalRequestId, s.ApprovalRequestComment, s.Reason),
        _ => null
    };

    private static ReservationListItem Item(
        Guid id, Guid roomId, Guid organizerId, string organizerName, DateTime start, DateTime end, string purpose,
        List<string> equipment, string status, bool requiresApproval, Guid? approvalId, string? requestComment,
        string? decisionComment) => new()
    {
        ReservationId = id, RoomId = roomId, OrganizerId = organizerId, OrganizerName = organizerName, StartTime = start,
        EndTime = end, Purpose = purpose, SelectedEquipment = [.. equipment], Status = status,
        RequiresApproval = requiresApproval, ApprovalRequestId = approvalId, ApprovalRequestComment = requestComment,
        ApprovalDecisionComment = decisionComment
    };

    private static string? ToRow(ITagStatePayload state)
    {
        return state switch
        {
            ApprovalRequestState.ApprovalRequestPending s => Row(s.ApprovalRequestId, s.ReservationId, s.RoomId,
                s.RequesterId, s.ApproverIds, s.RequestedAt, s.RequestComment, "Pending", null, null),
            ApprovalRequestState.ApprovalRequestApproved s => Row(s.ApprovalRequestId, s.ReservationId, s.RoomId,
                s.RequesterId, [AdminId], s.RequestedAt, s.RequestComment, "Approved", s.DecidedAt, s.Comment),
            ApprovalRequestState.ApprovalRequestRejected s => Row(s.ApprovalRequestId, s.ReservationId, s.RoomId,
                s.RequesterId, [AdminId], s.RequestedAt, s.RequestComment, "Rejected", s.DecidedAt, s.Comment),
            ApprovalRequestState.ApprovalRequestWithdrawn s => Row(s.ApprovalRequestId, s.ReservationId, s.RoomId,
                s.RequesterId, [AdminId], s.RequestedAt, s.RequestComment, "Cancelled", s.WithdrawnAt, s.Reason),
            _ => null
        };

        static string Row(Guid approvalRequestId, Guid reservationId, Guid roomId, Guid requesterId, List<Guid> approverIds,
            DateTime requestedAt, string? requestComment, string status, DateTime? decidedAt, string? decisionComment) =>
            Json(new
            {
                ApprovalRequestId = approvalRequestId, ReservationId = reservationId, RoomId = roomId,
                RequesterId = requesterId, ApproverIds = approverIds, RequestedAt = requestedAt,
                RequestComment = requestComment, Status = status, DecidedAt = decidedAt, DecisionComment = decisionComment
            });
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
}
