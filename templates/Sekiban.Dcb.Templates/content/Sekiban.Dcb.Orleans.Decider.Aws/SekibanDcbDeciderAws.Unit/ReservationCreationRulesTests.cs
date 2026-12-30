using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.EventSource;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.EventSource.MeetingRoom.Room;
using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.UserMonthlyReservation;
using Dcb.MeetingRoomModels.Tags;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Testing;

namespace SekibanDcbDeciderAws.Unit;

public class ReservationCreationRulesTests
{
    private ISekibanExecutor _executor = null!;
    private Guid _roomId;
    private Guid _userId;

    private InMemoryEventStore _store = null!;
    private Guid _reservationId;

    [SetUp]
    public async Task SetUp()
    {
        var domain = DomainType.GetDomainTypes();
        _store = new InMemoryEventStore(domain.EventTypes);
        _executor = new InMemoryDcbExecutorForTesting(domain, _store);
        _roomId = Guid.CreateVersion7();
        _userId = Guid.CreateVersion7();
        await _executor.ExecuteAsync(new CreateRoom
        {
            RoomId = _roomId, Name = "Test room", Location = "Test floor", Capacity = 4,
            Equipment = [" Screen ", "Mic"], RequiresApproval = false
        });
        await _executor.ExecuteAsync(new RegisterUser
        {
            UserId = _userId, DisplayName = "Test user", Email = "user@example.com", MonthlyReservationLimit = 1
        });
        await _executor.ExecuteAsync(new GrantUserAccess { UserId = _userId, InitialRole = "User" });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Equipment_UsesCatalogSpellingInSelectionOrder(bool quick)
    {
        await CreateAsync(quick, NextMonth(), equipment: [" mic ", " ", "SCREEN", "Mic"]);
        var state = await _executor.GetTagStateAsync<ReservationProjector>(new ReservationTag(_reservationId));
        var items = state.Payload switch
        {
            ReservationState.ReservationDraft draft => draft.SelectedEquipment,
            ReservationState.ReservationConfirmed confirmed => confirmed.SelectedEquipment,
            _ => throw new AssertionException("Unexpected reservation state")
        };
        Assert.That(items, Is.EqualTo(new[] { "Mic", "Screen" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void UnknownEquipment_IsRejected(bool quick)
    {
        var error = Assert.ThrowsAsync<CommandRejectedException>(() =>
            CreateAsync(quick, NextMonth(), equipment: [" Fan ", "fan"]));
        Assert.That(error!.Message, Is.EqualTo("Selected equipment is not available in this room: Fan"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InactiveRoom_WritesNothing(bool quick)
    {
        await _executor.ExecuteAsync(new DeactivateRoom { RoomId = _roomId });
        var before = await _store.GetEventCountAsync();
        Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(quick, NextMonth()));
        Assert.That(await _store.GetEventCountAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task CancelledReservation_StillCountsTowardLimit()
    {
        var start = NextMonth();
        await CreateAsync(true, start);
        await _executor.ExecuteAsync(new CancelReservation
        {
            ReservationId = _reservationId, RequestedByUserId = _userId, Reason = "Cancelled"
        });
        Assert.That(await CountAsync(start), Is.EqualTo(1));
        Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(false, start.AddHours(2)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OrdinaryUserAtLimit_IsRejected(bool quick)
    {
        var start = NextMonth();
        await CreateAsync(quick, start);
        var error = Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(quick, start.AddHours(2)));
        Assert.That(error!.Message, Is.EqualTo("Monthly reservation limit exceeded (1)."));
        Assert.That(await CountAsync(start), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Administrator_IsExemptFromWindowAndLimit(bool quick)
    {
        // The administrator flag comes from the authenticated role (set by the API on the command)
        var start = NextMonth().AddMonths(1);
        await CreateAsync(quick, start, isAdmin: true);
        await CreateAsync(quick, start.AddHours(2), isAdmin: true);
        Assert.That(await CountAsync(start), Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AdministratorWithoutADirectoryEntry_CanReserve(bool quick)
    {
        _userId = Guid.CreateVersion7();
        await CreateAsync(quick, NextMonth(), isAdmin: true);
        Assert.That(await CountAsync(NextMonth()), Is.EqualTo(1));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task DeactivatedUser_IsRejected(bool quick, bool isAdmin)
    {
        await _executor.ExecuteAsync(new DeactivateUser { UserId = _userId });
        var before = await _store.GetEventCountAsync();
        var error = Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(quick, NextMonth(), isAdmin: isAdmin));
        Assert.That(error!.Message, Is.EqualTo("User is deactivated."));
        Assert.That(await _store.GetEventCountAsync(), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DomainAdminRole_WithoutTheAuthenticatedAdminFlag_IsNotExempt(bool quick)
    {
        // The domain UserAccess role is not used for authorization
        await _executor.ExecuteAsync(new GrantUserRole { UserId = _userId, Role = "Admin" });
        var error = Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(quick, NextMonth().AddMonths(1)));
        Assert.That(error!.Message, Is.EqualTo("Reservations can only be made for this month or next month."));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OrdinaryUserOutsideWindow_IsRejected(bool quick)
    {
        var error = Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(quick, NextMonth().AddMonths(1)));
        Assert.That(error!.Message, Is.EqualTo("Reservations can only be made for this month or next month."));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task QuickReservation_IsCountedAgainstEitherPath(bool nextQuick)
    {
        var start = NextMonth();
        await CreateAsync(true, start);
        Assert.That(await CountAsync(start), Is.EqualTo(1));
        var error = Assert.ThrowsAsync<CommandRejectedException>(() => CreateAsync(nextQuick, start.AddHours(2)));
        Assert.That(error!.Message, Is.EqualTo("Monthly reservation limit exceeded (1)."));
    }

    private static DateTime NextMonth()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, 1, 12, 0, 0, DateTimeKind.Utc).AddMonths(1);
    }

    private async Task<int> CountAsync(DateTime start)
    {
        var state = await _executor.GetTagStateAsync<UserMonthlyReservationProjector>(
            UserMonthlyReservationTag.FromStartTime(_userId, start));
        return ((UserMonthlyReservationState)state.Payload).RequestsCountedTowardLimit;
    }

    private async Task CreateAsync(bool quick, DateTime start, bool isAdmin = false, List<string>? equipment = null)
    {
        _reservationId = Guid.CreateVersion7();
        if (quick)
        {
            await _executor.ExecuteAsync(new CreateQuickReservation
            {
                ReservationId = _reservationId, SelectedEquipment = equipment ?? [], RoomId = _roomId, OrganizerId = _userId,
                StartTime = start, EndTime = start.AddHours(1), Purpose = "Test reservation",
                ActingUserIsAdmin = isAdmin
            });
        }
        else
        {
            await _executor.ExecuteAsync(new CreateReservationDraft
            {
                ReservationId = _reservationId, SelectedEquipment = equipment ?? [], RoomId = _roomId, OrganizerId = _userId,
                StartTime = start, EndTime = start.AddHours(1), Purpose = "Test reservation",
                ActingUserIsAdmin = isAdmin
            });
        }
    }
}
