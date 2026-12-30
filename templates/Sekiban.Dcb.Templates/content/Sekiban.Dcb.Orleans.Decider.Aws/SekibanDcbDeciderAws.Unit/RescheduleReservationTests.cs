using Dcb.EventSource;
using Dcb.EventSource.MeetingRoom.Queries;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.EventSource.MeetingRoom.Room;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.UserMonthlyReservation;
using Dcb.MeetingRoomModels.Tags;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>
///     Moving a reservation: who may do it, and what happens to the room's schedule and the monthly count.
///     The rules on the times themselves are tested with the decider.
/// </summary>
public class RescheduleReservationTests
{
    private static readonly Guid RoomId = Guid.CreateVersion7();
    private static readonly Guid OrganizerId = Guid.CreateVersion7();
    private static readonly DateTime Start = NextMonthAt(9);

    private InMemoryEventStore _store = null!;
    private ISekibanExecutor _executor = null!;
    private Guid _reservationId;

    [SetUp]
    public async Task SetUp()
    {
        var domain = DomainType.GetDomainTypes();
        _store = new InMemoryEventStore(domain.EventTypes);
        _executor = new InMemoryDcbExecutorForTesting(domain, _store);
        await _executor.ExecuteAsync(new CreateRoom { RoomId = RoomId, Name = "Room", Location = "1F", Capacity = 4 });
        _reservationId = await ReserveAsync(Start);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OrganizerOrAdministrator_MovesTheReservation(bool asAdministrator)
    {
        await RescheduleAsync(Start.AddHours(3), asAdministrator ? Guid.CreateVersion7() : OrganizerId, asAdministrator);

        var confirmed = (ReservationState.ReservationConfirmed)await StateAsync(_reservationId);
        Assert.That((confirmed.StartTime, confirmed.EndTime), Is.EqualTo((Start.AddHours(3), Start.AddHours(4))));
        var item = (await _executor.QueryAsync(new GetReservationListQuery())).Items.Single();
        Assert.That((item.Status, item.StartTime), Is.EqualTo(("Confirmed", Start.AddHours(3))));
    }

    [Test]
    public async Task AnotherUser_IsForbidden()
    {
        var before = await _store.GetEventCountAsync();
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => RescheduleAsync(Start.AddHours(3), Guid.CreateVersion7()));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => RescheduleAsync(Start.AddHours(3), Guid.Empty));
        Assert.That(await _store.GetEventCountAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task MonthlyCount_StaysAtOne()
    {
        await RescheduleAsync(Start.AddDays(1), OrganizerId);
        var monthly = await _executor.GetTagStateAsync<UserMonthlyReservationProjector>(
            UserMonthlyReservationTag.FromStartTime(OrganizerId, Start));
        Assert.That(((UserMonthlyReservationState)monthly.Payload).RequestsCountedTowardLimit, Is.EqualTo(1));
    }

    [Test]
    public async Task OldTimeIsFree_AndNewTimeIsTaken()
    {
        await RescheduleAsync(Start.AddHours(3), OrganizerId);
        await ReserveAsync(Start);
        AssertRejected("conflicts", () => ReserveAsync(Start.AddHours(3)));
    }

    [Test]
    public async Task OverlapWithItself_IsAllowed_ButNotWithAnother()
    {
        await RescheduleAsync(Start.AddMinutes(30), OrganizerId);
        await ReserveAsync(Start.AddHours(3));
        AssertRejected("conflicts", () => RescheduleAsync(Start.AddHours(2.5), OrganizerId));
    }

    [Test]
    public async Task OverlapWithAHold_IsRejected()
    {
        await HoldAsync(Start.AddHours(3), Start.AddHours(4));
        AssertRejected("conflicts", () => RescheduleAsync(Start.AddHours(3), OrganizerId));
    }

    [Test]
    public async Task InactiveRoom_IsRejected()
    {
        await _executor.ExecuteAsync(new DeactivateRoom { RoomId = RoomId });
        AssertRejected("inactive", () => RescheduleAsync(Start.AddHours(3), OrganizerId));
    }

    [Test]
    public async Task RoomThatNowRequiresApproval_IsRejected()
    {
        await _executor.ExecuteAsync(new UpdateRoom
            { RoomId = RoomId, Name = "Room", Location = "1F", Capacity = 4, RequiresApproval = true });
        AssertRejected("requires approval", () => RescheduleAsync(Start.AddHours(3), OrganizerId));
    }

    [Test]
    public void UnknownReservation_IsRejected()
    {
        _reservationId = Guid.CreateVersion7();
        AssertRejected("not found", () => RescheduleAsync(Start.AddHours(3), OrganizerId));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DayThatTheReservationLeft_HasNoFalseConflict(bool cancelAfterwards)
    {
        // Confirming a hold checks the schedule of each day. Reserve the evening of the old day until the
        // next noon, around the new time: this conflicts only as long as the moved reservation exists.
        await RescheduleAsync(Start.AddDays(1), OrganizerId);
        if (!cancelAfterwards)
        {
            AssertRejected("conflicts", () => HoldAsync(Start.AddHours(9), Start.AddDays(1).AddHours(3)));
            return;
        }

        await _executor.ExecuteAsync(new CancelReservation
            { ReservationId = _reservationId, Reason = "Mistake", RequestedByUserId = OrganizerId });
        var next = await HoldAsync(Start.AddHours(9), Start.AddDays(1).AddHours(3));
        await _executor.ExecuteAsync(new ConfirmReservation { ReservationId = next, RoomId = RoomId });
        Assert.That(await StateAsync(next), Is.InstanceOf<ReservationState.ReservationConfirmed>());
    }

    private static void AssertRejected(string message, Func<Task> execute) =>
        Assert.That(Assert.ThrowsAsync<CommandRejectedException>(() => execute())!.Message, Does.Contain(message));

    private Task RescheduleAsync(DateTime start, Guid requestedBy, bool isAdmin = false) =>
        _executor.ExecuteAsync(new RescheduleReservation
        {
            ReservationId = _reservationId, StartTime = start, EndTime = start.AddHours(1),
            RequestedByUserId = requestedBy, ActingUserIsAdmin = isAdmin
        });

    private async Task<Guid> ReserveAsync(DateTime start)
    {
        var id = Guid.CreateVersion7();
        await _executor.ExecuteAsync(new CreateQuickReservation
        {
            ReservationId = id, RoomId = RoomId, OrganizerId = OrganizerId, OrganizerName = "Alice",
            StartTime = start, EndTime = start.AddHours(1), Purpose = "Sync"
        });
        return id;
    }

    private async Task<Guid> HoldAsync(DateTime start, DateTime end)
    {
        var id = Guid.CreateVersion7();
        await _executor.ExecuteAsync(new CreateReservationDraft
        {
            ReservationId = id, RoomId = RoomId, OrganizerId = OrganizerId, OrganizerName = "Alice",
            StartTime = start, EndTime = end, Purpose = "Workshop"
        });
        await _executor.ExecuteAsync(new CommitReservationHold { ReservationId = id, RequestedByUserId = OrganizerId });
        return id;
    }

    private async Task<ITagStatePayload> StateAsync(Guid id) =>
        (await _executor.GetTagStateAsync(new TagStateId(new ReservationTag(id), nameof(ReservationProjector)))).Payload;

    private static DateTime NextMonthAt(int hour)
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, 1, hour, 0, 0, DateTimeKind.Utc).AddMonths(1).AddDays(2);
    }
}
