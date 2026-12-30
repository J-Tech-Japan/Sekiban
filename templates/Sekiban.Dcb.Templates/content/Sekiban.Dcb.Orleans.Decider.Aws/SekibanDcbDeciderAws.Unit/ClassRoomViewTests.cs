using Dcb.EventSource.MaterializedViews;
using Dcb.ImmutableModels.Events.ClassRoom;
using Dcb.ImmutableModels.Events.Enrollment;
using Dcb.ImmutableModels.Events.Student;
using NUnit.Framework;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>The lists of classrooms, students and enrollments must agree with each other.</summary>
[Category("Docker")]
public class ClassRoomViewTests
{
    private static readonly Paging All = new(1000, 0);

    [Test]
    public async Task ListsShowWhoIsEnrolledWhere()
    {
        Guid math = Guid.CreateVersion7(), art = Guid.CreateVersion7(), alice = Guid.CreateVersion7(), bob = Guid.CreateVersion7();
        await using var view = await ViewUnderTest<ClassRoomEnrollmentMvV1>.BuildAsync(
        [
            new ClassRoomCreated(math, "Math", 2),
            new ClassRoomCreated(art, "Art", 5),
            new StudentCreated(alice, "Alice", 3),
            new StudentCreated(bob, "Bob", 1),
            new StudentEnrolledInClassRoom(alice, math),
            new StudentEnrolledInClassRoom(alice, art),
            new StudentEnrolledInClassRoom(bob, math),
            new StudentDroppedFromClassRoom(alice, art)
        ]);

        await AssertListsAsync();
        await view.ApplyEverythingAgainAsync();
        await AssertListsAsync();

        async Task AssertListsAsync()
        {
            await using var open = await view.OpenAsync();
            Assert.That(
                (await open.ListClassRoomsAsync(All, default)).Select(room => (room.Name, room.EnrolledCount, room.RemainingCapacity, room.IsFull)),
                Is.EqualTo(new[] { ("Art", 0, 5, false), ("Math", 2, 0, true) }));

            var students = await open.ListStudentsAsync(All, default);
            Assert.That(students.Select(student => (student.Name, student.MaxClassCount)), Is.EqualTo(new[] { ("Alice", 3), ("Bob", 1) }));
            Assert.That(students.Select(student => student.EnrolledClassRoomIds), Is.All.EqualTo(new[] { math }));

            Assert.That(
                (await open.ListEnrollmentsAsync(null, null, All, default)).Select(row => (row.StudentName, row.ClassRoomName)),
                Is.EqualTo(new[] { ("Bob", "Math"), ("Alice", "Math") }));
            Assert.That((await open.ListEnrollmentsAsync(null, bob, All, default)).Single().StudentId, Is.EqualTo(bob));
            Assert.That(await open.ListEnrollmentsAsync(art, null, All, default), Is.Empty);

            Assert.That((await open.ListClassRoomsAsync(new Paging(1, 1), default)).Single().Name, Is.EqualTo("Math"));
        }
    }
}
