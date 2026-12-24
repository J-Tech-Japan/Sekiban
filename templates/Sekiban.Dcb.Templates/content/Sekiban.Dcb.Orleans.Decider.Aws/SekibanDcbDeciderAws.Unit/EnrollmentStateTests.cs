using Dcb.EventSource;
using Dcb.EventSource.ClassRoom;
using Dcb.EventSource.Enrollment;
using Dcb.EventSource.Student;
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
