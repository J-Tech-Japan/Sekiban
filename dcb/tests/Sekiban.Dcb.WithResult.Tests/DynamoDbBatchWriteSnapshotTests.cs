using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Dcb.Domain;
using Dcb.Domain.Student;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.DynamoDB;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Storage;
using Xunit;
using Sekiban.Dcb.TestSupport;

namespace Sekiban.Dcb.Tests;

/// <summary>
/// G69 proofs for the batch-write option snapshot. The guarded client rejects the service-invalid empty and oversized
/// request shapes, while the operation tests prove that the production path never creates them for a valid snapshot.
/// </summary>
public sealed class DynamoDbBatchWriteSnapshotTests
{
    [Fact]
    public async Task DynamoWriteParity()
    {
        var (_, options, client) = NewStore(1);
        var types = new SwitchingSerializer();
        var store = new DynamoDbEventStore(new DynamoDbContext(client.Client, Options.Create(options)), types, types);
        var ev = CreateTypedEvent("Student:1");
        Assert.Empty((await store.WriteEventsAsync([])).Events);
        Assert.Empty((await store.WriteSerializableEventsAsync([])).TagWrites);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => store.WriteEventsAsync(
            [ev, ev with { Id = Guid.NewGuid(), Payload = new SwitchingSerializer.InvalidPayload() }]));
        Assert.Empty(client.TransactionRequests);
        Assert.Empty(client.BatchRequests);

        types.Service = "original";
        var typed = await store.WriteEventsAsync([ev]);
        Assert.Same(ev, Assert.Single(typed.Events));
        Assert.Equal("changed", types.Service);
        types.Service = "original";
        var raw = await store.WriteSerializableEventsAsync([ev.ToSerializableEvent(DomainType.GetDomainTypes().EventTypes)]);
        Assert.Equal(typed.TagWrites.Select(t => (t.Tag, t.Version)), raw.TagWrites.Select(t => (t.Tag, t.Version)));
        var rows = client.BatchRequests.SelectMany(r => r.RequestItems.Values).SelectMany(r => r)
            .Select(r => r.PutRequest.Item).ToList();
        Assert.Equal(4, rows.Count);
        foreach (var row in rows)
        {
            Assert.Equal("original", row["serviceId"].S);
            row.Remove("timestamp");
            row.Remove("createdAt");
        }
        Assert.Equivalent(rows.Take(2), rows.Skip(2), strict: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(26)]
    public async Task InvalidBatchWriteSizes_AreReturnedForTypedAndSerializedBeforeAnyWrite(int invalidSize)
    {
        var (store, options, client) = NewStore(maxTransactionItems: 1);
        options.MaxBatchWriteItems = invalidSize;

        var typed = await store.WriteEventsAsync([CreateTypedEvent("typed-invalid")]).AsResultBoxAsync();
        AssertInvalidBatchWriteOption(typed.GetException(), invalidSize);
        Assert.Empty(client.BatchRequests);
        Assert.Empty(client.TransactionRequests);

        client.ClearRequests();
        var serialized = await store.WriteSerializableEventsAsync([CreateSerializedEvent(["serialized-invalid"])]).AsResultBoxAsync();
        AssertInvalidBatchWriteOption(serialized.GetException(), invalidSize);
        Assert.Empty(client.BatchRequests);
        Assert.Empty(client.TransactionRequests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    public async Task ValidBatchWriteSizes_AreUsedForEventAndTagRequests(int chunkSize)
    {
        var (store, options, client) = NewStore(maxTransactionItems: 100);
        options.MaxBatchWriteItems = chunkSize;

        var result = await store.WriteSerializableEventsAsync([CreateSerializedEvent(
            Enumerable.Range(0, 100).Select(index => $"tag-{index}").ToArray())]).AsResultBoxAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal([1], RequestSizes(client, options.EventsTableName));
        Assert.Equal(
            Enumerable.Repeat(chunkSize, 100 / chunkSize)
                .Append(100 % chunkSize)
                .Where(size => size > 0),
            RequestSizes(client, options.TagsTableName));
    }

    [Fact]
    public async Task MidOperationOptionMutation_UsesOneSnapshotForEventsAndTags()
    {
        var (store, options, client) = NewStore(maxTransactionItems: 100);
        options.MaxBatchWriteItems = 25;
        client.AfterBatchWrite = (tableName, dispatchNumber) =>
        {
            if (dispatchNumber == 1 && tableName == options.EventsTableName)
                options.MaxBatchWriteItems = 0;
        };

        var result = await store.WriteSerializableEventsAsync(CreateMultiEventBatch()).AsResultBoxAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal([25, 1], RequestSizes(client, options.EventsTableName));
        Assert.Equal([25, 25, 25, 25, 25], RequestSizes(client, options.TagsTableName));
        Assert.Equal(0, options.MaxBatchWriteItems);
    }

    [Fact]
    public async Task MidOperationOptionMutationTo26_DoesNotSilentlyDropTheLastEvent()
    {
        var (store, options, client) = NewStore(maxTransactionItems: 100);
        options.MaxBatchWriteItems = 25;
        client.AfterBatchWrite = (tableName, dispatchNumber) =>
        {
            if (dispatchNumber == 1 && tableName == options.EventsTableName)
                options.MaxBatchWriteItems = 26;
        };

        var result = await store.WriteSerializableEventsAsync(CreateMultiEventBatch()).AsResultBoxAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal([25, 1], RequestSizes(client, options.EventsTableName));
        Assert.Equal([25, 25, 25, 25, 25], RequestSizes(client, options.TagsTableName));
        Assert.Equal(26, client.PersistedEventKeys.Count);
    }

    [Fact]
    public async Task TagFailure_RollsBackWithTheSameSnapshotAndPreservesOriginalException()
    {
        var (store, options, client) = NewStore(maxTransactionItems: 100);
        options.MaxBatchWriteItems = 25;
        var failure = new InvalidOperationException("injected tag failure");
        client.AfterBatchWrite = (tableName, dispatchNumber) =>
        {
            if (dispatchNumber == 1 && tableName == options.EventsTableName)
                options.MaxBatchWriteItems = 0;
        };
        client.BatchWriteFailure = (tableName, _) =>
            tableName == options.TagsTableName ? failure : null;

        var result = await store.WriteSerializableEventsAsync(CreateMultiEventBatch()).AsResultBoxAsync();

        Assert.False(result.IsSuccess);
        Assert.Same(failure, result.GetException());
        Assert.Equal([25, 1, 25, 1], RequestSizes(client, options.EventsTableName));
        Assert.Equal([25], RequestSizes(client, options.TagsTableName));
        Assert.Empty(client.PersistedEventKeys);
    }

    [Fact]
    public async Task NextOperationReadsAChangedBatchSizeAfterThePreviousOperation()
    {
        var (store, options, client) = NewStore(maxTransactionItems: 1);
        options.MaxBatchWriteItems = 25;

        var first = await store.WriteSerializableEventsAsync([CreateSerializedEvent(["first"]) ]).AsResultBoxAsync();
        Assert.True(first.IsSuccess);

        client.ClearRequests();
        options.MaxBatchWriteItems = 10;
        var second = await store.WriteSerializableEventsAsync(CreateSimpleEventBatch(26)).AsResultBoxAsync();

        Assert.True(second.IsSuccess);
        Assert.Equal([10, 10, 6], RequestSizes(client, options.EventsTableName));
        Assert.Equal([10, 10, 6], RequestSizes(client, options.TagsTableName));
    }

    [Fact]
    public async Task InvalidBatchOptionDoesNotAffectTransactionOrConditionalPaths()
    {
        var (store, options, client) = NewStore(maxTransactionItems: 100);
        options.MaxBatchWriteItems = 0;

        var result = await store.WriteSerializableEventsAsync([CreateSerializedEvent(["transaction"]) ]).AsResultBoxAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(client.BatchRequests);
        Assert.Single(client.TransactionRequests);

        client.ClearRequests();
        var conditional = await store.AppendIfUniqueAsync(
            new ConditionalAppendRequest(
                "g69-conditional",
                CreateTypedEvent("conditional").ToSerializableEvent(DomainType.GetDomainTypes().EventTypes))).AsResultBoxAsync();

        Assert.True(
            conditional.IsSuccess,
            conditional.IsSuccess ? string.Empty : conditional.GetException().ToString());
        Assert.Empty(client.BatchRequests);
        Assert.Single(client.TransactionRequests);
    }

    [Fact]
    public async Task DiResolvedOptionsMutationBeforeBatchFallbackIsValidatedWithoutDispatch()
    {
        var eventTableName = $"g69-di-events-{Guid.NewGuid():N}";
        var client = CreateClient();
        client.EventsTableName = eventTableName;

        using var provider = new ServiceCollection()
            .AddSingleton(DomainType.GetDomainTypes())
            .AddSekibanDcbDynamoDb(client.Client, options =>
            {
                options.AutoCreateTables = false;
                options.EventsTableName = eventTableName;
                options.TagsTableName = $"g69-di-tags-{Guid.NewGuid():N}";
                options.ProjectionStatesTableName = $"g69-di-projection-{Guid.NewGuid():N}";
            })
            .BuildServiceProvider();

        var resolvedOptions = provider.GetRequiredService<IOptions<DynamoDbEventStoreOptions>>().Value;
        var store = provider.GetRequiredService<DynamoDbEventStore>();
        resolvedOptions.MaxBatchWriteItems = 0;

        var result = await store.WriteSerializableEventsAsync([
            CreateSerializedEvent(Enumerable.Range(0, 100).Select(index => $"di-tag-{index}").ToArray())
        ]).AsResultBoxAsync();

        AssertInvalidBatchWriteOption(result.GetException(), 0);
        Assert.Empty(client.BatchRequests);
        Assert.Empty(client.TransactionRequests);
    }

    [Fact]
    public async Task GuardedClientRejectsServiceInvalidEmptyAndOversizedBatchRequests()
    {
        var client = CreateClient();

        foreach (var count in new[] { 0, 26 })
        {
            var request = new BatchWriteItemRequest
            {
                RequestItems = new Dictionary<string, List<WriteRequest>>
                {
                    ["events"] = Enumerable.Range(0, count)
                        .Select(_ => new WriteRequest { PutRequest = new PutRequest { Item = [] } })
                        .ToList()
                }
            };

            await Assert.ThrowsAsync<AmazonDynamoDBException>(() => client.Client.BatchWriteItemAsync(request));
        }
    }

    private static void AssertInvalidBatchWriteOption(Exception exception, int expectedValue)
    {
        var argument = Assert.IsType<ArgumentOutOfRangeException>(exception);
        Assert.Equal(nameof(DynamoDbEventStoreOptions.MaxBatchWriteItems), argument.ParamName);
        Assert.Equal(expectedValue, argument.ActualValue);
    }

    private static (DynamoDbEventStore Store, DynamoDbEventStoreOptions Options, RecordingDynamoDb Client) NewStore(
        int maxTransactionItems)
    {
        var options = new DynamoDbEventStoreOptions
        {
            AutoCreateTables = false,
            EventsTableName = $"g69-events-{Guid.NewGuid():N}",
            TagsTableName = $"g69-tags-{Guid.NewGuid():N}",
            ProjectionStatesTableName = $"g69-projection-{Guid.NewGuid():N}",
            MaxTransactionItems = maxTransactionItems
        };
        var client = CreateClient();
        client.EventsTableName = options.EventsTableName;
        var domain = DomainType.GetDomainTypes();
        var store = new DynamoDbEventStore(
            new DynamoDbContext(client.Client, Options.Create(options)),
            domain.EventTypes,
            new FixedServiceIdProvider("g69"));
        return (store, options, client);
    }

    private static RecordingDynamoDb CreateClient()
    {
        var client = System.Reflection.DispatchProxy.Create<IAmazonDynamoDB, RecordingDynamoDb>();
        return (RecordingDynamoDb)(object)client;
    }

    private static List<int> RequestSizes(RecordingDynamoDb client, string tableName) =>
        client.BatchRequests
            .Where(request => request.RequestItems.Count == 1 && request.RequestItems.ContainsKey(tableName))
            .Select(request => request.RequestItems[tableName].Count)
            .ToList();

    private static List<SerializableEvent> CreateMultiEventBatch()
    {
        return Enumerable.Range(0, 26)
            .Select(index => CreateSerializedEvent(
                index == 0
                    ? Enumerable.Range(0, 100).Select(tagIndex => $"large-tag-{tagIndex}").ToArray()
                    : [$"tag-{index}"],
                $"event-{index}"))
            .ToList();
    }

    private static List<SerializableEvent> CreateSimpleEventBatch(int count) =>
        Enumerable.Range(0, count)
            .Select(index => CreateSerializedEvent([$"next-{index}"]))
            .ToList();

    private static Event CreateTypedEvent(string tag)
    {
        var id = Guid.CreateVersion7();
        return new Event(
            new StudentCreated(id, "g69", 1),
            SortableUniqueId.GenerateNew(),
            nameof(StudentCreated),
            id,
            new EventMetadata("cause", "correlation", "user"),
            [tag]);
    }

    private static SerializableEvent CreateSerializedEvent(
        IReadOnlyList<string> tags,
        string eventType = nameof(StudentCreated)) =>
        new(
            [],
            SortableUniqueId.GenerateNew(),
            Guid.CreateVersion7(),
            new EventMetadata("cause", "correlation", "user"),
            tags.ToList(),
            eventType);

    private sealed class FixedServiceIdProvider(string serviceId) : IServiceIdProvider
    {
        public string GetCurrentServiceId() => serviceId;
    }

    public class RecordingDynamoDb : System.Reflection.DispatchProxy
    {
        public List<BatchWriteItemRequest> BatchRequests { get; } = [];
        public List<TransactWriteItemsRequest> TransactionRequests { get; } = [];
        public HashSet<string> PersistedEventKeys { get; } = [];
        public string EventsTableName { get; set; } = string.Empty;
        public Action<string, int>? AfterBatchWrite { get; set; }
        public Func<string, int, Exception?>? BatchWriteFailure { get; set; }
        public IAmazonDynamoDB Client => (IAmazonDynamoDB)(object)this;

        public void ClearRequests()
        {
            BatchRequests.Clear();
            TransactionRequests.Clear();
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            var argument = args is { Length: > 0 } ? args[0] : null;

            if (name == nameof(IAmazonDynamoDB.BatchWriteItemAsync) && argument is BatchWriteItemRequest batch)
            {
                BatchRequests.Add(batch);
                var dispatchNumber = BatchRequests.Count;
                foreach (var (tableName, writes) in batch.RequestItems)
                {
                    if (writes.Count is < 1 or > 25)
                        throw new AmazonDynamoDBException(
                            $"BatchWriteItem request for {tableName} contained {writes.Count} items.");

                    var failure = BatchWriteFailure?.Invoke(tableName, dispatchNumber);
                    if (failure is not null)
                        throw failure;

                    foreach (var write in writes)
                    {
                        if (write.PutRequest?.Item is { } put)
                        {
                            if (tableName == EventsTableName)
                                PersistedEventKeys.Add(ItemKey(put));
                        }
                        else if (write.DeleteRequest?.Key is { } delete && tableName == EventsTableName)
                            PersistedEventKeys.Remove(ItemKey(delete));
                    }

                    AfterBatchWrite?.Invoke(tableName, dispatchNumber);
                }

                return Task.FromResult(new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>>()
                });
            }

            if (name == nameof(IAmazonDynamoDB.TransactWriteItemsAsync) &&
                argument is TransactWriteItemsRequest transaction)
            {
                TransactionRequests.Add(transaction);
                foreach (var item in transaction.TransactItems)
                {
                    if (item.Put?.Item is { } put && item.Put.TableName == EventsTableName)
                        PersistedEventKeys.Add(ItemKey(put));
                }

                return Task.FromResult(new TransactWriteItemsResponse());
            }

            if (name == "Dispose" || name.StartsWith("get_", StringComparison.Ordinal))
                return null;

            throw new NotSupportedException($"RecordingDynamoDb does not support {name}");
        }

        private static string ItemKey(IReadOnlyDictionary<string, AttributeValue> item) =>
            string.Join("|", item.TryGetValue("pk", out var pk) ? pk.S : string.Empty,
                item.TryGetValue("sk", out var sk) ? sk.S : string.Empty);
    }
}
