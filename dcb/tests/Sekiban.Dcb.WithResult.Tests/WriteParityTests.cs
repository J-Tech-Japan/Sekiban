using Dcb.Domain;
using Dcb.Domain.Student;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Sqlite;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.TestSupport;

namespace Sekiban.Dcb.Tests;

public class WriteParityTests
{
    [Fact]
    public async Task SqliteWriteParity()
    {
        var id = Guid.NewGuid();
        var tag = new StudentTag(id);
        var ev = new Event(new StudentCreated(id, "test", 1), SortableUniqueId.GenerateNew(),
            nameof(StudentCreated), id, new EventMetadata("c", "c", "test"), [((ITag)tag).GetTag()]);
        var serialized = ev.ToSerializableEvent(DomainType.GetDomainTypes().EventTypes);
        var path = Path.GetTempFileName();
        try
        {
            var types = new SwitchingSerializer();
            var store = new SqliteEventStore(path, types, serviceIdProvider: types);
            Assert.Empty((await store.WriteEventsAsync([])).Events);
            Assert.Empty((await store.WriteSerializableEventsAsync([])).TagWrites);
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => store.WriteEventsAsync(
                [ev, ev with { Id = Guid.NewGuid(), Payload = new SwitchingSerializer.InvalidPayload() }]));
            types.Service = "original";
            Assert.Null(await store.ReadSerializableEventAsync(id));
            Assert.Empty(await store.ReadTagsAsync(tag));
            var typed = await store.WriteEventsAsync([ev]);
            Assert.Same(ev, Assert.Single(typed.Events));
            Assert.Equal("changed", types.Service);
            types.Service = "original";
            Assert.Equivalent(serialized, await store.ReadSerializableEventAsync(id));
            Assert.Equal(id, Assert.Single(await store.ReadTagsAsync(tag)).EventId);
            types.Service = "second";
            var raw = await store.WriteSerializableEventsAsync([serialized]);
            Assert.Equivalent(serialized, await store.ReadSerializableEventAsync(id));
            Assert.Equal(id, Assert.Single(await store.ReadTagsAsync(tag)).EventId);
            Assert.Equal(typed.TagWrites.Select(t => (t.Tag, t.Version)), raw.TagWrites.Select(t => (t.Tag, t.Version)));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
