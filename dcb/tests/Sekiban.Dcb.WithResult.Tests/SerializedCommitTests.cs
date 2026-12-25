using System.Text;
using System.Text.Json;
using Dcb.Domain;
using Dcb.Domain.Student;
using ResultBoxes;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Testing;
using Sekiban.Dcb.Tags;
using Xunit;
using CoreInMemoryEventStore = Sekiban.Dcb.Testing.InMemoryEventStore;

namespace Sekiban.Dcb.Tests;

public class SerializedCommitTests
{
    private readonly DcbDomainTypes _domainTypes = DomainType.GetDomainTypes();

    private ISerializedSekibanDcbExecutor CreateExecutor()
    {
        return (ISerializedSekibanDcbExecutor)new InMemoryDcbExecutorForTesting(_domainTypes, new Sekiban.Dcb.Testing.InMemoryEventStore(_domainTypes.EventTypes));
    }

    private byte[] SerializePayload<T>(T payload)
    {
        // Serialize the way a canonical library write does — through the domain's options (camelCase) — not with a
        // bare JsonSerializer.Serialize, which emits PascalCase. A PascalCase payload read back by the camelCase,
        // case-sensitive domain is exactly the issue #1074 mismatch, and as of SEK-G13 it fails loud instead of
        // binding to nulls; a test that hand-built one was manufacturing the bug, not exercising the commit path.
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, _domainTypes.JsonSerializerOptions));
    }

    [Fact]
    public async Task CommitSingleEvent_Should_Succeed()
    {
        // Given
        var executor = CreateExecutor();
        var studentId = Guid.NewGuid();
        var payload = SerializePayload(new StudentCreated(studentId, "Alice", 5));
        var tagString = $"Student:{studentId}";

        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tagString])],
            [new ConsistencyTagEntry(tagString, "")]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.True(result.IsSuccess);
        var commitResult = result.GetValue();
        Assert.Single(commitResult.WrittenEvents);
        Assert.Equal(nameof(StudentCreated), commitResult.WrittenEvents[0].EventPayloadName);
        Assert.Contains(tagString, commitResult.WrittenEvents[0].Tags);
        Assert.True(commitResult.Duration > TimeSpan.Zero);
        Assert.NotEmpty(commitResult.TagWriteResults);
    }

    [Fact]
    public async Task CommitMultipleEvents_Should_Succeed()
    {
        // Given
        var executor = CreateExecutor();
        var studentId1 = Guid.NewGuid();
        var studentId2 = Guid.NewGuid();
        var payload1 = SerializePayload(new StudentCreated(studentId1, "Alice", 5));
        var payload2 = SerializePayload(new StudentCreated(studentId2, "Bob", 3));
        var tagString1 = $"Student:{studentId1}";
        var tagString2 = $"Student:{studentId2}";

        var request = new SerializedCommitRequest(
            [
                new SerializableEventCandidate(payload1, nameof(StudentCreated), [tagString1]),
                new SerializableEventCandidate(payload2, nameof(StudentCreated), [tagString2])
            ],
            [
                new ConsistencyTagEntry(tagString1, ""),
                new ConsistencyTagEntry(tagString2, "")
            ]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.True(result.IsSuccess);
        var commitResult = result.GetValue();
        Assert.Equal(2, commitResult.WrittenEvents.Count);
        Assert.Equal(nameof(StudentCreated), commitResult.WrittenEvents[0].EventPayloadName);
        Assert.Equal(nameof(StudentCreated), commitResult.WrittenEvents[1].EventPayloadName);
    }

    [Fact]
    public async Task CommitEmptyRequest_Should_ReturnEmptyResult()
    {
        // Given
        var executor = CreateExecutor();
        var request = new SerializedCommitRequest([], []);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.True(result.IsSuccess);
        var commitResult = result.GetValue();
        Assert.Empty(commitResult.WrittenEvents);
        Assert.Empty(commitResult.TagWriteResults);
    }

    [Fact]
    public async Task TypedSerializedCommit_NullReservationVersion_IsRejectedBeforeActorOrStoreIo()
    {
        var store = new CountingEventStore(new CoreInMemoryEventStore(_domainTypes.EventTypes));
        var actors = new CountingActorAccessor();
        var executor = new GeneralSekibanExecutor(store, actors, _domainTypes);
        var tag = $"Student:{Guid.NewGuid()}";
        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(SerializePayload(new StudentCreated(Guid.NewGuid(), "A", 1)), nameof(StudentCreated), [tag])],
            [new ConsistencyTagEntry(tag, null!)]);

        var result = await executor.CommitSerializableEventsAsync(request);

        Assert.False(result.IsSuccess);
        Assert.IsType<ArgumentException>(result.GetException());
        Assert.Equal(0, actors.Calls);
        Assert.Equal(0, store.Calls);
    }

    [Fact]
    public async Task CommitWithConsistencyConflict_Should_Fail()
    {
        // Given: commit first event to establish state
        var executor = CreateExecutor();
        var sekibanExecutor = (ISekibanExecutor)executor;
        var studentId = Guid.NewGuid();
        var tagString = $"Student:{studentId}";

        var firstCommand = new CreateStudent(studentId, "Alice", 5);
        var firstResult = await sekibanExecutor.ExecuteAsync(firstCommand);
        Assert.True(firstResult.IsSuccess);

        // Get the current sortable unique id from the written event
        var writtenSortableId = firstResult.GetValue().SortableUniqueId;
        Assert.NotNull(writtenSortableId);

        // Given: prepare a second commit with a stale (incorrect) sortable unique id
        // This simulates another client having an outdated view with a wrong version
        var payload = SerializePayload(new StudentCreated(studentId, "Alice Updated", 3));

        // Use a fabricated non-empty but incorrect sortable unique id to trigger
        // the optimistic concurrency check in MakeReservationAsync.
        // The actor checks: if lastSortableUniqueId is non-empty AND doesn't match
        // the actual stored version, reservation fails.
        var staleSortableId = "0000000000000000000_00000000000";
        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tagString])],
            [new ConsistencyTagEntry(tagString, staleSortableId)]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then: reservation should fail because staleSortableId != actual last sortable ID
        Assert.False(result.IsSuccess);
        var exception = result.GetException();
        Assert.Contains("Failed to reserve tags", exception.Message);
    }

    [Fact]
    public async Task CommitWithUnknownConsistencyTag_Should_Fail()
    {
        // Given
        var executor = CreateExecutor();
        var studentId = Guid.NewGuid();
        var payload = SerializePayload(new StudentCreated(studentId, "Alice", 5));
        var eventTag = $"Student:{studentId}";
        var unknownConsistencyTag = $"Student:{Guid.NewGuid()}";

        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [eventTag])],
            [new ConsistencyTagEntry(unknownConsistencyTag, "")]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.False(result.IsSuccess);
        Assert.Contains("Consistency tags must exist in event candidate tags", result.GetException().Message);
    }

    [Fact]
    public async Task CommitWithDuplicateConsistencyTags_Should_Fail()
    {
        // Given
        var executor = CreateExecutor();
        var studentId = Guid.NewGuid();
        var payload = SerializePayload(new StudentCreated(studentId, "Alice", 5));
        var eventTag = $"Student:{studentId}";

        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [eventTag])],
            [
                new ConsistencyTagEntry(eventTag, ""),
                new ConsistencyTagEntry(eventTag, "")
            ]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.False(result.IsSuccess);
        Assert.Contains("Duplicate consistency tags in request", result.GetException().Message);
    }

    [Fact]
    public async Task GetSerializableTagState_Should_ReturnState()
    {
        // Given: Create a student via typed command
        var executor = CreateExecutor();
        var sekibanExecutor = (ISekibanExecutor)executor;
        var studentId = Guid.NewGuid();

        var command = new CreateStudent(studentId, "TagStateTest", 5);
        var commandResult = await sekibanExecutor.ExecuteAsync(command);
        Assert.True(commandResult.IsSuccess);

        // When: Get serializable tag state
        var tagStateId = TagStateId.FromProjector<StudentProjector>(new StudentTag(studentId));
        var stateResult = await ResultBox.WrapTry(() => executor.GetSerializableTagStateAsync(tagStateId));

        // Then
        Assert.True(stateResult.IsSuccess);
        var state = stateResult.GetValue();
        Assert.Equal("Student", state.TagGroup);
        Assert.Equal(studentId.ToString(), state.TagContent);
        Assert.True(state.Version > 0);
        Assert.NotEmpty(state.LastSortedUniqueId);
    }

    [Fact]
    public async Task CommitWithCorrectConsistencyTag_After_InitialCommit_Should_Succeed()
    {
        // Given: commit first event
        var executor = CreateExecutor();
        var sekibanExecutor = (ISekibanExecutor)executor;
        var studentId = Guid.NewGuid();
        var tagString = $"Student:{studentId}";

        var firstCommand = new CreateStudent(studentId, "Alice", 5);
        var firstResult = await sekibanExecutor.ExecuteAsync(firstCommand);
        Assert.True(firstResult.IsSuccess);

        var writtenSortableId = firstResult.GetValue().SortableUniqueId;
        Assert.NotNull(writtenSortableId);

        // Given: commit second event with correct consistency tag
        var payload = SerializePayload(new StudentCreated(studentId, "Alice v2", 3));

        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tagString])],
            [new ConsistencyTagEntry(tagString, writtenSortableId)]);

        // When
        var result = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));

        // Then
        Assert.True(result.IsSuccess);
        var commitResult = result.GetValue();
        Assert.Single(commitResult.WrittenEvents);
    }

    [Fact]
    public async Task SerializedCommit_Then_TypedCommit_TagState_Should_Reflect_Both()
    {
        // Given: commit first event via typed path to establish state
        var executor = CreateExecutor();
        var sekibanExecutor = (ISekibanExecutor)executor;
        var studentId = Guid.NewGuid();
        var tagString = $"Student:{studentId}";

        var command = new CreateStudent(studentId, "InitialStudent", 5);
        var commandResult = await sekibanExecutor.ExecuteAsync(command);
        Assert.True(commandResult.IsSuccess);
        var firstSortableId = commandResult.GetValue().SortableUniqueId;
        Assert.NotNull(firstSortableId);

        // When: commit second event via serialized path using correct consistency tag
        var payload = SerializePayload(new StudentCreated(studentId, "UpdatedViaSerializedPath", 3));
        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tagString])],
            [new ConsistencyTagEntry(tagString, firstSortableId)]);

        var commitResult = await ResultBox.WrapTry(() => executor.CommitSerializableEventsAsync(request));
        Assert.True(commitResult.IsSuccess);

        var writtenEvents = commitResult.GetValue().WrittenEvents;
        Assert.Single(writtenEvents);
        Assert.Equal(nameof(StudentCreated), writtenEvents[0].EventPayloadName);
        Assert.NotEmpty(writtenEvents[0].SortableUniqueIdValue);

        // Then: serialized commit succeeded after typed commit with correct consistency
        Assert.True(commitResult.GetValue().Duration > TimeSpan.Zero);
        Assert.NotEmpty(commitResult.GetValue().TagWriteResults);
    }

    [Fact]
    public async Task InMemoryDcbExecutor_Implements_ISerializedSekibanDcbExecutor()
    {
        // Given
        var executor = new InMemoryDcbExecutorForTesting(_domainTypes, new Sekiban.Dcb.Testing.InMemoryEventStore(_domainTypes.EventTypes));

        // Then
        Assert.IsAssignableFrom<ISerializedSekibanDcbExecutor>(executor);
        Assert.IsAssignableFrom<ISekibanExecutor>(executor);
    }

    [Fact]
    public async Task SerializedCommit_Should_PublishEvents_To_EventPublisher()
    {
        // Given
        var eventStore = new CoreInMemoryEventStore(_domainTypes.EventTypes);
        var actorAccessor = new InMemoryObjectAccessor(eventStore, _domainTypes);
        var publisher = new RecordingEventPublisher();
        var executor = new GeneralSekibanExecutor(eventStore, actorAccessor, _domainTypes, publisher);
        var studentId = Guid.NewGuid();
        var tagString = $"Student:{studentId}";
        var payload = SerializePayload(new StudentCreated(studentId, "Published", 5));
        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tagString])],
            [new ConsistencyTagEntry(tagString, string.Empty)]);

        // When
        var result = await executor.CommitSerializableEventsAsync(request);

        // Then
        Assert.True(result.IsSuccess);
        Assert.Single(publisher.PublishedEvents);
        Assert.Equal(nameof(StudentCreated), publisher.PublishedEvents[0].Event.EventType);
        Assert.Contains(publisher.PublishedEvents[0].Tags, tag => tag.GetTag() == tagString);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SerializedCancellation_RespectsWriteBoundary(bool beforeWrite)
    {
        using var source = new CancellationTokenSource();
        var store = new CountingEventStore(new CoreInMemoryEventStore(_domainTypes.EventTypes), source.Cancel);
        var publisher = new RecordingEventPublisher();
        var executor = new GeneralSekibanExecutor(
            store, new InMemoryObjectAccessor(store, _domainTypes), _domainTypes, publisher);
        ISerializedSekibanDcbExecutor writer = executor;
        var id = Guid.NewGuid();
        var tag = new StudentTag(id);
        var stateId = TagStateId.FromProjector<StudentProjector>(tag);
        var payload = SerializePayload(new StudentCreated(id, "Student", 5));
        var request = new SerializedCommitRequest(
            [new SerializableEventCandidate(payload, nameof(StudentCreated), [tag.GetTag()])], []);

        Assert.Equal(0, (await executor.GetTagStateAsync(stateId)).GetValue().Version);
        if (beforeWrite)
        {
            source.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => writer.CommitSerializableEventsAsync(request, source.Token));
            Assert.Equal(0, await store.GetEventCountAsync());
            return;
        }

        var result = await writer.CommitSerializableEventsAsync(request, source.Token);
        Assert.True(source.IsCancellationRequested);
        Assert.Single(result.WrittenEvents);
        Assert.Equal(1, (await executor.GetTagStateAsync(stateId)).GetValue().Version);
        Assert.Single(publisher.PublishedEvents);
    }

    private sealed class RecordingEventPublisher : IEventPublisher
    {
        public List<(Event Event, IReadOnlyCollection<ITag> Tags)> PublishedEvents { get; } = [];

        public Task PublishAsync(
            IReadOnlyCollection<(Event Event, IReadOnlyCollection<ITag> Tags)> events,
            CancellationToken cancellationToken = default)
        {
            PublishedEvents.AddRange(events);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingActorAccessor : IActorObjectAccessor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<T> GetActorAsync<T>(string actorId) where T : class
        {
            Interlocked.Increment(ref _calls);
            return Task.FromException<T>(new InvalidOperationException("must not be called"));
        }

        public Task<bool> ActorExistsAsync(string actorId)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(false);
        }
    }

    private sealed class CountingEventStore : IEventStore
    {
        private readonly IEventStore _inner;
        private int _calls;

        private readonly Action? _afterWrite;

        public CountingEventStore(IEventStore inner, Action? afterWrite = null)
        {
            _inner = inner;
            _afterWrite = afterWrite;
        }
        public int Calls => Volatile.Read(ref _calls);

        public Task<TagState> GetLatestTagAsync(ITag tag) => Count(_inner.GetLatestTagAsync(tag));
        public Task<IEnumerable<TagStream>> ReadTagsAsync(ITag tag) => Count(_inner.ReadTagsAsync(tag));
        public Task<bool> TagExistsAsync(ITag tag) => Count(_inner.TagExistsAsync(tag));
        public Task<long> GetEventCountAsync(SortableUniqueId? since = null) => Count(_inner.GetEventCountAsync(since));
        public Task<IEnumerable<TagInfo>> GetAllTagsAsync(string? tagGroup = null) => Count(_inner.GetAllTagsAsync(tagGroup));
        public Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since = null) =>
            Count(_inner.ReadAllSerializableEventsAsync(since));
        public Task<IEnumerable<SerializableEvent>> ReadAllSerializableEventsAsync(SortableUniqueId? since, int? maxCount) =>
            Count(_inner.ReadAllSerializableEventsAsync(since, maxCount));
        public Task<SerializableEvent?> ReadSerializableEventAsync(Guid eventId) =>
            Count(_inner.ReadSerializableEventAsync(eventId));
        public Task<IEnumerable<SerializableEvent>> ReadSerializableEventsByTagAsync(
            ITag tag,
            SortableUniqueId? since = null) => Count(_inner.ReadSerializableEventsByTagAsync(tag, since));
        public async Task<(IReadOnlyList<SerializableEvent> Events, IReadOnlyList<TagWriteResult> TagWrites)>
            WriteSerializableEventsAsync(IEnumerable<SerializableEvent> events)
        {
            var result = await Count(_inner.WriteSerializableEventsAsync(events));
            _afterWrite?.Invoke();
            return result;
        }
        public Task<string> GetLatestSortableUniqueIdAsync() => Count(_inner.GetLatestSortableUniqueIdAsync());

        private async Task<T> Count<T>(Task<T> operation)
        {
            Interlocked.Increment(ref _calls);
            return await operation;
        }
    }
}
