using Dcb.EventSource.MaterializedViews;
using Dcb.ImmutableModels.Events.ClassRoom;
using Dcb.ImmutableModels.Events.Enrollment;
using Dcb.ImmutableModels.Events.Student;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.Events.Room;
using Dcb.MeetingRoomModels.Events.UserDirectory;
using NUnit.Framework;
using Sekiban.Dcb.Events;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>What goes into the views must come out unchanged and in a fixed order.</summary>
[Category("Docker")]
public class ViewDataTests
{
    private static readonly Paging All = new(1000, 0);
    private static readonly DateTime Start = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    // Upper case before lower case, then kana and kanji
    private static readonly string[] NamesInOrder = ["Beta", "alpha", "beta", "あおい", "アオイ", "会議室", "会議室 2"];

    [Test]
    public async Task NamesAreOrderedByCharacterCode()
    {
        var shuffled = NamesInOrder.Reverse().ToList();
        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
            shuffled.Select(name => new RoomCreated(Guid.CreateVersion7(), name, 4, "本社 3階", ["プロジェクター"], false)));
        await using var openRooms = await rooms.OpenAsync();
        var rows = await openRooms.ListRoomsAsync(All, default);
        Assert.That(rows.Select(row => row.Name), Is.EqualTo(NamesInOrder));
        Assert.That(rows.Select(row => row.Location), Is.All.EqualTo("本社 3階"));
        Assert.That(rows.Select(row => row.Equipment), Is.All.EqualTo(new[] { "プロジェクター" }));

        await using var users = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(
            shuffled.Select(name => new UserRegistered(Guid.CreateVersion7(), name, "a@example.com", null, Start, 5)));
        await using var openUsers = await users.OpenAsync();
        Assert.That((await openUsers.ListUsersAsync(false, All, default)).Select(row => row.DisplayName), Is.EqualTo(NamesInOrder));

        await using var classes = await ViewUnderTest<ClassRoomEnrollmentMvV1>.BuildAsync(shuffled.SelectMany(name => new IEventPayload[]
        {
            new ClassRoomCreated(Guid.CreateVersion7(), name, 5), new StudentCreated(Guid.CreateVersion7(), name, 5)
        }));
        await using var openClasses = await classes.OpenAsync();
        Assert.That((await openClasses.ListClassRoomsAsync(All, default)).Select(row => row.Name), Is.EqualTo(NamesInOrder));
        Assert.That((await openClasses.ListStudentsAsync(All, default)).Select(row => row.Name), Is.EqualTo(NamesInOrder));
    }

    [Test]
    public async Task EqualNamesHaveAFixedOrderAcrossPages()
    {
        // The first and the last characters of the ids give opposite orders.
        var ids = Enumerable.Range(0, 10).Select(i => new Guid($"{i}0000000-0000-4000-8000-00000000000{9 - i}")).ToList();
        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            .. ids.Select(id => new RoomCreated(id, "Room", 4, "1F", [], false)),
            .. ids.Select(id => new ReservationDraftCreated(id, ids[0], ids[0], "Alice", Start, Start.AddHours(1), "Sync")),
            .. ids.Select(id => new ApprovalFlowStarted(id, id, ids[0], ids[0], [], Start, null))
        ]);
        await using var open = await rooms.OpenAsync();
        await AssertPagesAsync(async paging => (await open.ListRoomsAsync(paging, default)).Select(row => row.RoomId));
        await AssertPagesAsync(async paging => (await open.ListReservationsAsync(null, paging, default)).Select(row => row.ReservationId));
        await AssertPagesAsync(async paging => (await open.ListApprovalRequestsAsync(true, paging, default)).Select(row => row.ApprovalRequestId));

        await using var classes = await ViewUnderTest<ClassRoomEnrollmentMvV1>.BuildAsync(
            ids.SelectMany(id => new IEventPayload[] { new ClassRoomCreated(id, "Class", 5), new StudentCreated(id, "Alice", 5) }));
        await using var openClasses = await classes.OpenAsync();
        await AssertPagesAsync(async paging => (await openClasses.ListClassRoomsAsync(paging, default)).Select(row => row.ClassRoomId));
        await AssertPagesAsync(async paging => (await openClasses.ListStudentsAsync(paging, default)).Select(row => row.StudentId));

        await using var users = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(
            ids.Select(id => new UserRegistered(id, "Alice", "a@example.com", null, Start, 5)));
        await using var openUsers = await users.OpenAsync();
        await AssertPagesAsync(async paging => (await openUsers.ListUsersAsync(false, paging, default)).Select(row => row.UserId));

        async Task AssertPagesAsync(Func<Paging, Task<IEnumerable<Guid>>> read)
        {
            var pages = new List<Guid>();
            for (var page = 1; page <= 5; page++)
            {
                pages.AddRange(await read(Paging.From(page, 3)));
            }

            Assert.That(pages, Is.EqualTo(ids));
        }
    }

    [Test]
    public async Task TimesKeepTheirFractionAndComeBackAsUtc()
    {
        // The databases keep microseconds; the last digit is cut off.
        var time = Start.AddTicks(1_234_567);
        var expected = Start.AddTicks(1_234_560);
        var id = Guid.CreateVersion7();
        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            new ReservationDraftCreated(id, id, id, "Alice", time, DateTime.SpecifyKind(time.AddHours(1), DateTimeKind.Unspecified), "Sync"),
            new ApprovalFlowStarted(id, id, id, id, [id], time, null),
            new ApprovalDecisionRecorded(id, id, id, ApprovalDecision.Approved, null, time.ToLocalTime())
        ]);
        await using var open = await rooms.OpenAsync();
        var reservation = (await open.ListReservationsAsync(null, All, default)).Single();
        AssertTime(reservation.StartTime, expected);
        AssertTime(reservation.EndTime, expected.AddHours(1));
        var request = (await open.ListApprovalRequestsAsync(false, All, default)).Single();
        AssertTime(request.RequestedAt, expected);
        AssertTime(request.DecidedAt, expected);
        AssertTime(request.StartTime, expected);

        await using var users = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(
            [new UserRegistered(id, "Alice", "a@example.com", null, time, 5)]);
        await using var openUsers = await users.OpenAsync();
        AssertTime((await openUsers.ListUsersAsync(true, All, default)).Single().RegisteredAt, expected);

        static void AssertTime(DateTime? actual, DateTime wanted) =>
            Assert.That((actual, actual?.Kind), Is.EqualTo(((DateTime?)wanted, (DateTimeKind?)DateTimeKind.Utc)));
    }

    [Test]
    public async Task MissingValuesStayNull()
    {
        var id = Guid.CreateVersion7();
        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            new ReservationDraftCreated(id, id, id, "", Start, Start.AddHours(1), ""),
            new ReservationHoldCommitted(id, id, id, "", Start, Start.AddHours(1), "", false, null, null),
            new ReservationConfirmed(id, id, id, Start, Start.AddHours(1), "", Start, null),
            new ApprovalFlowStarted(id, Guid.CreateVersion7(), id, id, [], Start, null)
        ]);
        await using var open = await rooms.OpenAsync();
        var reservation = (await open.ListReservationsAsync(id, All, default)).Single();
        Assert.That(
            (reservation.OrganizerName, reservation.Purpose, reservation.Status, reservation.ApprovalRequestId,
                reservation.ApprovalRequestComment, reservation.ApprovalDecisionComment),
            Is.EqualTo(("", "", "Confirmed", (Guid?)null, (string?)null, (string?)null)));
        // Its reservation and its room are not in the view.
        var request = (await open.ListApprovalRequestsAsync(true, All, default)).Single();
        Assert.That(
            (request.RoomName, request.OrganizerId, request.StartTime, request.RequestComment, request.DecidedAt, request.DecisionComment),
            Is.EqualTo(((string?)null, (Guid?)null, (DateTime?)null, (string?)null, (DateTime?)null, (string?)null)));

        await using var users = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(
            [new UserRegistered(id, "Alice", "a@example.com", null, Start, 5)]);
        await using var openUsers = await users.OpenAsync();
        Assert.That((await openUsers.ListUsersAsync(true, All, default)).Single().Department, Is.Null);
    }

    [Test]
    public async Task ListsCanBeEmptyOrLong()
    {
        var approvers = Enumerable.Range(0, 200).Select(_ => Guid.CreateVersion7()).ToList();
        var equipment = Enumerable.Range(0, 200).Select(i => $"機器 {i} \"{new string('x', 50)}\"").ToList();
        Guid few = Guid.CreateVersion7(), many = Guid.CreateVersion7();
        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            new RoomCreated(few, "A", 4, "1F", [], false),
            new RoomCreated(many, "B", 4, "1F", equipment, false),
            new ApprovalFlowStarted(few, few, few, few, [], Start.AddHours(1), null),
            new ApprovalFlowStarted(many, many, many, many, approvers, Start, null)
        ]);
        await using var open = await rooms.OpenAsync();
        Assert.That((await open.ListRoomsAsync(All, default)).Select(row => row.Equipment), Is.EqualTo(new[] { [], equipment }));
        Assert.That((await open.ListApprovalRequestsAsync(true, All, default)).Select(row => row.ApproverIds),
            Is.EqualTo(new[] { [], approvers }));

        // More classes than fit into 4000 characters, in the order of the enrollments
        await using var classes = await ViewUnderTest<ClassRoomEnrollmentMvV1>.BuildAsync(
        [
            new StudentCreated(few, "A", 5), new StudentCreated(many, "B", 500),
            .. approvers.Select(id => new ClassRoomCreated(id, "Class", 5)),
            .. approvers.AsEnumerable().Reverse().Select(id => new StudentEnrolledInClassRoom(many, id))
        ]);
        await using var openClasses = await classes.OpenAsync();
        Assert.That((await openClasses.ListStudentsAsync(All, default)).Select(row => row.EnrolledClassRoomIds),
            Is.EqualTo(new[] { [], approvers.AsEnumerable().Reverse() }));
    }

    [Test]
    public async Task AnOlderEventChangesNothing()
    {
        Guid room = Guid.CreateVersion7(), student = Guid.CreateVersion7();
        await using var classes = await ViewUnderTest<ClassRoomEnrollmentMvV1>.BuildAsync(
        [
            new ClassRoomCreated(room, "Math", 5), new StudentCreated(student, "Alice", 5),
            new StudentEnrolledInClassRoom(student, room), new StudentDroppedFromClassRoom(student, room)
        ]);
        await classes.ApplyOlderAsync(new ClassRoomCreated(room, "Old", 1));
        await classes.ApplyOlderAsync(new StudentCreated(student, "Old", 1));
        await classes.ApplyOlderAsync(new StudentEnrolledInClassRoom(student, room));
        await using var openClasses = await classes.OpenAsync();
        Assert.That((await openClasses.ListClassRoomsAsync(All, default)).Select(row => (row.Name, row.EnrolledCount)), Is.EqualTo(new[] { ("Math", 0) }));
        Assert.That((await openClasses.ListStudentsAsync(All, default)).Single().EnrolledClassRoomIds, Is.Empty);
        Assert.That(await openClasses.ListEnrollmentsAsync(null, null, All, default), Is.Empty);

        await using var rooms = await ViewUnderTest<MeetingRoomMvV1>.BuildAsync(
        [
            new RoomCreated(room, "Board", 8, "2F", ["Projector"], true),
            new ReservationDraftCreated(room, room, student, "Alice", Start, Start.AddHours(1), "Sync"),
            new ApprovalFlowStarted(room, room, room, student, [student], Start, null)
        ]);
        await rooms.ApplyOlderAsync(new RoomUpdated(room, "Old", 1, "1F", [], false));
        await rooms.ApplyOlderAsync(new RoomDeactivated(room, null, Start));
        await rooms.ApplyOlderAsync(new ReservationCancelled(room, room, Start, Start.AddHours(1), "Old", Start));
        await rooms.ApplyOlderAsync(new ApprovalRequestWithdrawn(room, room, "Old", Start));
        await using var openRooms = await rooms.OpenAsync();
        var row = (await openRooms.ListRoomsAsync(All, default)).Single();
        Assert.That((row.Name, row.Capacity, row.IsActive, row.RequiresApproval), Is.EqualTo(("Board", 8, true, true)));
        Assert.That((await openRooms.ListReservationsAsync(null, All, default)).Single().Status, Is.EqualTo("Draft"));
        Assert.That((await openRooms.ListApprovalRequestsAsync(true, All, default)).Single().DecisionComment, Is.Null);

        await using var users = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(
            [new UserRegistered(student, "Alice", "a@example.com", "Sales", Start, 5)]);
        await users.ApplyOlderAsync(new UserProfileUpdated(student, "Old", "old@example.com", null, 1));
        await users.ApplyOlderAsync(new UserDeactivated(student, null, Start));
        await using var openUsers = await users.OpenAsync();
        var user = (await openUsers.ListUsersAsync(true, All, default)).Single();
        Assert.That((user.DisplayName, user.Department), Is.EqualTo(("Alice", "Sales")));
    }

    [Test]
    public async Task TwoInstancesCanStartAtTheSameTime()
    {
        await ViewUnderTest<MeetingRoomMvV1>.CreateTwiceAtTheSameTimeAsync();
        await ViewUnderTest<ClassRoomEnrollmentMvV1>.CreateTwiceAtTheSameTimeAsync();
        await ViewUnderTest<UserDirectoryMvV1>.CreateTwiceAtTheSameTimeAsync();
    }
}
