using Dcb.EventSource;
using Dcb.EventSource.ClassRoom;
using Dcb.EventSource.Enrollment;
using Dcb.EventSource.Student;
using Dcb.ImmutableModels.States.ClassRoom;
using Dcb.ImmutableModels.States.Student;
using Dcb.ImmutableModels.Tags;
using NUnit.Framework;
using Dcb.MeetingRoomModels;
using Sekiban.Dcb;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;

namespace SekibanDcbDeciderAws.Unit;

public class EnrollmentStateTests
{
    /// <summary>
    ///     Runs every enrollment decision of <c>formal/transitions.json</c> through the real handlers. The student
    ///     and the classroom are each enrolled with someone else as well, so that a limit can be reached without
    ///     this enrollment.
    /// </summary>
    [TestCaseSource(nameof(Decisions))]
    public async Task EveryEnrollmentDecision(
        bool enrolled, bool studentAtLimit, bool classRoomAtLimit, bool canEnroll, bool canDrop)
    {
        foreach (var (enroll, allowed) in new[] { (true, canEnroll), (false, canDrop) })
        {
            var domain = DomainType.GetDomainTypes();
            var store = new InMemoryEventStore(domain.EventTypes);
            ISekibanExecutor executor = new InMemoryDcbExecutorForTesting(domain, store);
            var (student, otherStudent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            var (room, otherRoom) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            var count = enrolled ? 2 : 1;
            await executor.ExecuteAsync(new CreateStudent(student, "Student", studentAtLimit ? count : count + 1));
            await executor.ExecuteAsync(new CreateStudent(otherStudent, "Other"));
            await executor.ExecuteAsync(
                new CreateClassRoom(room, "Math", classRoomAtLimit ? count : count + 1), CreateClassRoomHandler.HandleAsync);
            await executor.ExecuteAsync(new CreateClassRoom(otherRoom, "Art"), CreateClassRoomHandler.HandleAsync);
            await EnrollAsync(student, otherRoom);
            await EnrollAsync(otherStudent, room);
            if (enrolled)
            {
                await EnrollAsync(student, room);
            }
            await AssertBothSidesAsync(enrolled);

            var before = await store.GetEventCountAsync();
            Func<Task> command = enroll ? () => EnrollAsync(student, room) : () => executor.ExecuteAsync(
                new DropStudentFromClassRoom(student, room), DropStudentFromClassRoomHandler.HandleAsync);
            if (allowed)
            {
                await command();
                Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before + 1));
                await AssertBothSidesAsync(enroll);
            }
            else
            {
                Assert.CatchAsync<ApplicationException>(() => command());
                Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before));
            }

            Task EnrollAsync(Guid studentId, Guid roomId) => executor.ExecuteAsync(
                new EnrollStudentInClassRoom(studentId, roomId), EnrollStudentInClassRoomHandler.HandleAsync);

            async Task AssertBothSidesAsync(bool expected)
            {
                var studentState = await executor.GetTagStateAsync(
                    new TagStateId(new StudentTag(student), nameof(StudentProjector)));
                var roomState = await executor.GetTagStateAsync(
                    new TagStateId(new ClassRoomTag(room), nameof(ClassRoomProjector)));
                var studentsInRoom = roomState.Payload switch
                {
                    AvailableClassRoomState available => available.EnrolledStudentIds,
                    FilledClassRoomState filled => filled.EnrolledStudentIds,
                    _ => throw new InvalidOperationException("The classroom does not exist.")
                };
                Assert.That(((StudentState)studentState.Payload).EnrolledClassRoomIds.Contains(room), Is.EqualTo(expected));
                Assert.That(studentsInRoom.Contains(student), Is.EqualTo(expected));
            }
        }
    }

    private static IEnumerable<TestCaseData> Decisions() =>
        from decision in TransitionTable.Root.GetProperty("enrollment").EnumerateArray()
        select new TestCaseData(new[]
            {
                "enrolled", "studentAtLimit", "classRoomAtLimit",
                nameof(EnrollStudentInClassRoom), nameof(DropStudentFromClassRoom)
            }.Select(name => (object)decision.GetProperty(name).GetBoolean()).ToArray());

    [Test]
    public void DecisionsCoverEverySituation() =>
        Assert.That(Decisions().Select(decision => string.Join(",", decision.Arguments.Take(3))).Distinct().Count(), Is.EqualTo(8));

    [Test]
    public async Task EnrollAndDropRejectUnexpectedClassRoomPayloadWithoutWriting()
    {
        var domain = DomainType.GetDomainTypes();
        var store = new InMemoryEventStore(domain.EventTypes);
        ISekibanExecutor executor = new InMemoryDcbExecutorForTesting(domain, store);
        var student = Guid.CreateVersion7();
        var room = Guid.CreateVersion7();
        await executor.ExecuteAsync(new CreateStudent(student, "Student", 3));
        await executor.ExecuteAsync(new CreateClassRoom(room, "Math", 5), CreateClassRoomHandler.HandleAsync);

        var enroll = new EnrollStudentInClassRoom(student, room);
        var before = await store.GetEventCountAsync();
        Assert.ThrowsAsync<CommandRejectedException>(() => executor.ExecuteAsync(enroll,
            (command, context) => EnrollStudentInClassRoomHandler.HandleAsync(command, new UnexpectedClassRoomContext(context))));
        Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before));
        await executor.ExecuteAsync(enroll, EnrollStudentInClassRoomHandler.HandleAsync);
        Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before + 1));

        var drop = new DropStudentFromClassRoom(student, room);
        Assert.ThrowsAsync<CommandRejectedException>(() => executor.ExecuteAsync(drop,
            (command, context) => DropStudentFromClassRoomHandler.HandleAsync(command, new UnexpectedClassRoomContext(context))));
        Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before + 1));
        await executor.ExecuteAsync(drop, DropStudentFromClassRoomHandler.HandleAsync);
        Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before + 2));
    }

    private sealed class UnexpectedClassRoomContext(ICommandContext inner) : ICommandContext
    {
        public async Task<TagState> GetStateAsync<TProjector>(ITag tag) where TProjector : ITagProjector<TProjector>
        {
            var state = await inner.GetStateAsync<TProjector>(tag);
            return tag is ClassRoomTag ? state with { Payload = StudentState.Empty } : state;
        }

        public Task<TagStateTyped<TState>> GetStateAsync<TState, TProjector>(ITag tag)
            where TState : ITagStatePayload where TProjector : ITagProjector<TProjector> =>
            inner.GetStateAsync<TState, TProjector>(tag);

        public Task<bool> TagExistsAsync(ITag tag) => inner.TagExistsAsync(tag);
        public Task<string> GetTagLatestSortableUniqueIdAsync(ITag tag) => inner.GetTagLatestSortableUniqueIdAsync(tag);
        public Task<EventOrNone> AppendEvent(IEventPayload ev, params ITag[] tags) => inner.AppendEvent(ev, tags);
        public Task<EventOrNone> AppendEvent(EventPayloadWithTags ev) => inner.AppendEvent(ev);
    }
}
