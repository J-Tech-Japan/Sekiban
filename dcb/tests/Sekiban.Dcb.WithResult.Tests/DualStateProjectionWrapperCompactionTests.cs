using ResultBoxes;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Queries;
using Sekiban.Dcb.Tags;
using System.Reflection;

namespace Sekiban.Dcb.Tests;

public class DualStateProjectionWrapperCompactionTests
{
    private readonly DcbDomainTypes _domainTypes;
    private readonly SimpleMultiProjectorTypes _multiProjectorTypes;

    public DualStateProjectionWrapperCompactionTests()
    {
        var eventTypes = new SimpleEventTypes();
        var tagTypes = new SimpleTagTypes();
        var tagProjectorTypes = new SimpleTagProjectorTypes();
        var tagStatePayloadTypes = new SimpleTagStatePayloadTypes();

        _multiProjectorTypes = new SimpleMultiProjectorTypes();
        _multiProjectorTypes.RegisterProjector<CountingProjector>();

        _domainTypes = new DcbDomainTypes(
            eventTypes,
            tagTypes,
            tagProjectorTypes,
            tagStatePayloadTypes,
            _multiProjectorTypes,
            new SimpleQueryTypes(),
            new System.Text.Json.JsonSerializerOptions());
    }

    [Fact]
    public void CompactSafeHistory_ShouldDropDuplicateTrackingForPromotedEvents()
    {
        var wrapper = CreateWrapper();
        var oldThreshold = new SortableUniqueId("000000000000000000000000000000000000000000000000");
        var now = DateTime.UtcNow;

        var event1 = CreateEvent(new CountedEvent(1), now);
        var event2 = CreateEvent(new CountedEvent(2), now.AddSeconds(1));

        wrapper.ProcessEvent(event1, oldThreshold, _domainTypes);
        wrapper.ProcessEvent(event2, oldThreshold, _domainTypes);

        Assert.Equal(2, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(2, GetPrivateCount(wrapper, "_processedEventIds"));

        var futureThreshold = SortableUniqueId.Generate(now.AddMinutes(5), Guid.Empty);
        var safeProjection = wrapper.GetSafeProjection(futureThreshold, _domainTypes);

        Assert.Equal(3, safeProjection.State.Total);
        Assert.Equal(0, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(2, GetPrivateCount(wrapper, "_processedEventIds"));

        ((IDualStateAccessor)wrapper).CompactSafeHistory();

        Assert.Equal(0, GetPrivateCount(wrapper, "_processedEventIds"));
    }

    [Fact]
    public void CompactSafeHistory_ShouldKeepOnlyBufferedDuplicateTracking()
    {
        var wrapper = CreateWrapper();
        var oldThreshold = new SortableUniqueId("000000000000000000000000000000000000000000000000");
        var now = DateTime.UtcNow;

        var safeEvent = CreateEvent(new CountedEvent(1), now);
        var bufferedEvent = CreateEvent(new CountedEvent(2), now.AddSeconds(1));

        var futureThreshold = SortableUniqueId.Generate(now.AddMinutes(5), Guid.Empty);
        wrapper.ProcessEvent(safeEvent, futureThreshold, _domainTypes);
        wrapper.ProcessEvent(bufferedEvent, oldThreshold, _domainTypes);

        Assert.Equal(1, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal(1, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(2, GetPrivateCount(wrapper, "_processedEventIds"));

        ((IDualStateAccessor)wrapper).CompactSafeHistory();

        Assert.Equal(0, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal(1, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(1, GetPrivateCount(wrapper, "_processedEventIds"));
        var safePayload = Assert.IsType<CountingProjector>(((IDualStateAccessor)wrapper).GetSafeProjectorPayload());
        Assert.Equal(1, safePayload.Total);

        var versionBeforeDuplicate = ((IDualStateAccessor)wrapper).UnsafeVersion;
        wrapper.ProcessEvent(bufferedEvent, oldThreshold, _domainTypes);

        Assert.Equal(versionBeforeDuplicate, ((IDualStateAccessor)wrapper).UnsafeVersion);
    }

    [Fact]
    public void CompactSafeHistory_ShouldNotThrow_WhenSafeAndBufferedHistoryAreEmpty()
    {
        var wrapper = CreateWrapper();

        var exception = Record.Exception(() => ((IDualStateAccessor)wrapper).CompactSafeHistory());

        Assert.Null(exception);
        Assert.Equal(0, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal(0, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(0, GetPrivateCount(wrapper, "_processedEventIds"));
    }

    [Fact]
    public void CompactSafeHistory_ShouldClearSortedSafeHistory_WhenSafeHistoryHadEntries()
    {
        var wrapper = CreateWrapper();
        var futureThreshold = SortableUniqueId.Generate(DateTime.UtcNow.AddMinutes(5), Guid.Empty);
        var now = DateTime.UtcNow;

        for (var i = 0; i < 32; i++)
        {
            wrapper.ProcessEvent(CreateEvent(new CountedEvent(1), now.AddSeconds(i)), futureThreshold, _domainTypes);
        }

        Assert.Equal(32, GetPrivateCount(wrapper, "_allSafeEvents"));

        ((IDualStateAccessor)wrapper).CompactSafeHistory();

        Assert.Equal(0, GetPrivateCount(wrapper, "_allSafeEvents"));
    }

    [Fact]
    public void PromotionAfterCompaction_ReconcilesServedState_WhenEntireBufferIsSkipped()
    {
        var wrapper = CreateWrapper();
        var accessor = (IDualStateAccessor)wrapper;
        var now = DateTime.UtcNow;
        var zero = new SortableUniqueId(new string('0', 48));
        var future = SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty);

        wrapper.ProcessEvent(CreateEvent(new CountedEvent(1), now), zero, _domainTypes);
        wrapper.ProcessEvent(CreateEvent(new CountedEvent(2), now.AddSeconds(1)), future, _domainTypes);
        accessor.CompactSafeHistory();

        Assert.Equal(3, wrapper.GetUnsafeProjection(_domainTypes).State.Total);
        Assert.Equal(2, accessor.UnsafeVersion);
        Assert.False(ReadSignal<bool>(wrapper, "IsServedIdenticalToSafe"));
        var versionBeforePromotion = wrapper.SafeVersion;
        Assert.Equal(1, versionBeforePromotion);

        var safe = wrapper.GetSafeProjection(future, _domainTypes);

        Assert.Equal(versionBeforePromotion, wrapper.SafeVersion);
        Assert.Equal("2", safe.State.Order);
        Assert.Equal(safe.State, wrapper.GetUnsafeProjection(_domainTypes).State);
        Assert.Equal(wrapper.SafeVersion, accessor.UnsafeVersion);
        Assert.True(ReadSignal<bool>(wrapper, "IsServedIdenticalToSafe"));
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("compact-before")]
    [InlineData("compact-after")]
    [InlineData("fresh")]
    public void AlreadySafeArrival_PromotesOlderBufferInOrder(string mode)
    {
        var now = DateTime.UtcNow;
        var zero = new SortableUniqueId(new string('0', 48));
        var future = SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty);
        var wrapper = mode == "restore"
            ? Restore(CreateEvent(new CountedEvent(1), now.AddMinutes(-1)), new CountingProjector())
            : CreateWrapper();
        if (mode == "compact-before") ((IDualStateAccessor)wrapper).CompactSafeHistory();
        var b = CreateEvent(new CountedEvent(2), now);
        var c = CreateEvent(new CountedEvent(3), now.AddSeconds(1));
        wrapper.ProcessEvent(b, zero, _domainTypes);
        if (mode == "compact-after") ((IDualStateAccessor)wrapper).CompactSafeHistory();
        wrapper.ProcessEvent(c, future, _domainTypes);
        var safe = wrapper.GetSafeProjection(future, _domainTypes);
        Assert.False(ReadSignal<bool>(wrapper, "RebuildRequired"));
        Assert.Equal("23", safe.State.Order);
        Assert.Equal(5, safe.State.Total);
        Assert.Equal("23", wrapper.GetUnsafeProjection(_domainTypes).State.Order);
        Assert.Equal(0, GetPrivateCount(wrapper, "_bufferedEvents"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactedEarlierEvent_IsIncludedEvenWhenThresholdMovesBack(bool promotion)
    {
        var now = DateTime.UtcNow;
        var zero = new SortableUniqueId(new string('0', 48));
        var future = SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty);
        var wrapper = CreateWrapper();
        var head = CreateEvent(new CountedEvent(3), now);
        wrapper.ProcessEvent(head, future, _domainTypes);
        ((IDualStateAccessor)wrapper).CompactSafeHistory();
        var late = CreateEvent(new CountedEvent(2), now.AddSeconds(-1));
        wrapper.ProcessEvent(late, promotion ? zero : future, _domainTypes);
        Assert.False(ReadSignal<bool>(wrapper, "RebuildRequired"));
        Assert.Equal("3", wrapper.GetUnsafeProjection(_domainTypes).State.Order);
        Assert.Equal(1, wrapper.SafeVersion);
        Assert.Equal(0, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(0, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal((0L, 1L), ReadSignal<(long, long)>(wrapper, "IncludedEvents"));
    }

    private DualStateProjectionWrapper<CountingProjector> Restore(Event head, CountingProjector payload) =>
        Assert.IsType<DualStateProjectionWrapper<CountingProjector>>(
            DualStateProjectionWrapperFactory.CreateFromRestoredSnapshot(payload,
                CountingProjector.MultiProjectorName, _multiProjectorTypes, _domainTypes,
                new string('0', 48), 7, Guid.Empty, head.SortableUniqueIdValue));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restored_head_and_older_events_skip_before_classification(bool behindThreshold)
    {
        var now = DateTime.UtcNow;
        var head = CreateEvent(new CountedEvent(2), now);
        var payload = new CountingProjector { Total = 3, Order = "12" };
        var wrapper = Restore(head, payload);
        var threshold = new SortableUniqueId(SortableUniqueId.Generate(now.AddMinutes(behindThreshold ? -1 : 1), Guid.Empty));
        var older = CreateEvent(new CountedEvent(1), now.AddSeconds(-1));
        foreach (var ev in new[] { older, head, older, head }) wrapper.ProcessEvent(ev, threshold, _domainTypes);
        Assert.Equal(payload, wrapper.GetUnsafeProjection(_domainTypes).State);
        Assert.Equal(7, ((IDualStateAccessor)wrapper).UnsafeVersion);
        Assert.Equal(7, wrapper.SafeVersion);
        Assert.Equal(0, GetPrivateCount(wrapper, "_bufferedEvents"));
        Assert.Equal(0, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal(2, GetPrivateCount(wrapper, "_processedEventIds"));
        Assert.Equal((1L, 1L), ReadSignal<(long, long)>(wrapper, "IncludedEvents"));
        Assert.False(ReadSignal<bool>(wrapper, "RebuildRequired"));
        var later = CreateEvent(new CountedEvent(3), now.AddSeconds(1));
        wrapper.ProcessEvent(later, SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty), _domainTypes);
        Assert.Equal(8, wrapper.SafeVersion);
        Assert.Equal("123", wrapper.GetUnsafeProjection(_domainTypes).State.Order);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Incremental_promotion_retains_and_counts_only_strictly_later_keys(bool mixed)
    {
        var now = DateTime.UtcNow;
        var head = CreateEvent(new CountedEvent(2), now);
        var wrapper = Restore(head, new CountingProjector { Total = 3, Order = "12" });
        // Arrival now filters these keys. Seed a pending batch directly to exercise promotion independently.
        var buffer = Assert.IsType<Dictionary<Guid, Event>>(wrapper.GetType()
            .GetField("_bufferedEvents", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wrapper));
        var earlier = CreateEvent(new CountedEvent(1), now.AddSeconds(-1));
        buffer[head.Id] = head;
        buffer[earlier.Id] = earlier;
        if (mixed)
        {
            var third = CreateEvent(new CountedEvent(3), now.AddSeconds(1)) with { Id = new Guid(1, 0, 0, new byte[8]) };
            var fourth = third with { Id = new Guid(2, 0, 0, new byte[8]), Payload = new CountedEvent(4) };
            buffer[fourth.Id] = fourth;
            buffer[third.Id] = third;
        }
        ((IDualStateAccessor)wrapper).PromoteBufferedEvents(SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty), _domainTypes);
        Assert.Empty(buffer);
        Assert.Equal(mixed ? 9 : 7, wrapper.SafeVersion);
        Assert.Equal(mixed ? "1234" : "12", wrapper.GetUnsafeProjection(_domainTypes).State.Order);
        Assert.Equal(mixed ? 2 : 0, GetPrivateCount(wrapper, "_allSafeEvents"));
        Assert.Equal((1L, 1L), ReadSignal<(long, long)>(wrapper, "IncludedEvents"));
        Assert.False(ReadSignal<bool>(wrapper, "RebuildRequired"));
    }

    [Fact]
    public void Live_head_uses_event_id_as_tiebreaker()
    {
        var now = DateTime.UtcNow;
        var future = SortableUniqueId.Generate(now.AddMinutes(1), Guid.Empty);
        var head = CreateEvent(new CountedEvent(2), now) with { Id = new Guid(2, 0, 0, new byte[8]) };
        var wrapper = CreateWrapper();
        wrapper.ProcessEvent(head, future, _domainTypes);
        ((IDualStateAccessor)wrapper).CompactSafeHistory();
        wrapper.ProcessEvent(head with { Id = new Guid(1, 0, 0, new byte[8]) }, future, _domainTypes);
        wrapper.ProcessEvent(head, future, _domainTypes);
        wrapper.ProcessEvent(head with { Id = new Guid(3, 0, 0, new byte[8]), Payload = new CountedEvent(3) }, future, _domainTypes);
        Assert.Equal("23", wrapper.GetUnsafeProjection(_domainTypes).State.Order);
        Assert.Equal((1L, 1L), ReadSignal<(long, long)>(wrapper, "IncludedEvents"));
    }

    private DualStateProjectionWrapper<CountingProjector> CreateWrapper() =>
        new(
            CountingProjector.GenerateInitialPayload(),
            CountingProjector.MultiProjectorName,
            _multiProjectorTypes,
            _domainTypes.JsonSerializerOptions);

    private static Event CreateEvent(CountedEvent payload, DateTime timestamp)
    {
        var eventId = Guid.NewGuid();
        return new Event(
            payload,
            SortableUniqueId.Generate(timestamp, eventId),
            typeof(CountedEvent).Name,
            eventId,
            new EventMetadata(eventId.ToString(), eventId.ToString(), "TestUser"),
            new List<string>());
    }

    private static T ReadSignal<T>(object wrapper, string property)
    {
        var contract = wrapper.GetType().GetInterfaces().Single(type => type.Name == "IDualStateRebuildSignals");
        return (T)contract.GetProperty(property)!.GetValue(wrapper)!;
    }

    private static int GetPrivateCount(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);

        var value = field!.GetValue(target);
        Assert.NotNull(value);

        var countProperty = value!.GetType().GetProperty("Count");
        Assert.NotNull(countProperty);

        return (int)countProperty!.GetValue(value)!;
    }

    public record CountedEvent(int Amount) : IEventPayload;

    public record CountingProjector : IMultiProjector<CountingProjector>
    {
        public int Total { get; init; }
        public string Order { get; init; } = string.Empty;

        public static string MultiProjectorName => "CountingProjector";
        public static string MultiProjectorVersion => "1.0.0";
        public static CountingProjector GenerateInitialPayload() => new();

        public static ResultBox<CountingProjector> Project(
            CountingProjector payload,
            Event ev,
            List<ITag> tags,
            DcbDomainTypes domainTypes,
            SortableUniqueId safeWindowThreshold)
        {
            return ev.Payload is CountedEvent counted
                ? ResultBox.FromValue(payload with { Total = payload.Total + counted.Amount, Order = payload.Order + counted.Amount })
                : ResultBox.FromValue(payload);
        }
    }
}
