using System.Text;
using System.Text.Json;
using Dcb.Domain;
using Dcb.Domain.Student;
using Microsoft.Data.Sqlite;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Sqlite;
using Xunit;
namespace Sekiban.Dcb.Tests;

/// <summary>
///     The 11 storage contract returns <c>null</c> only when no event with the id exists. A stored row that cannot be
///     read is a failure, reported with the same <see cref="KeyNotFoundException" /> the 10.x SQLite store returned.
/// </summary>
public class SqliteReadEventNotFoundTests : IDisposable
{
    private static readonly DcbDomainTypes Domain = DomainType.GetDomainTypes();
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sqlite-read-event-{Guid.NewGuid():N}.db");

    private static SerializableEvent Ev() => new(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new StudentCreated(Guid.NewGuid(), "n", 5), Domain.JsonSerializerOptions)),
        SortableUniqueId.Generate(DateTime.UtcNow, Guid.NewGuid()),
        Guid.NewGuid(),
        new EventMetadata("causation", "correlation", "test"),
        ["Student:1"],
        nameof(StudentCreated));

    [Fact]
    public async Task MissingEvent_IsNull()
    {
        var store = new SqliteEventStore(_dbPath, Domain.EventTypes);
        await store.WriteSerializableEventsAsync([Ev()]);

        Assert.Null(await store.ReadSerializableEventAsync(Guid.NewGuid()));
        Assert.Null(await store.ReadEventAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task SerializedReadPreservesUnknownPayload()
    {
        var store = new SqliteEventStore(_dbPath, Domain.EventTypes);
        var written = Ev() with { EventPayloadName = "FutureEvent", Payload = """{ "extra": 42 }"""u8.ToArray() };
        await store.WriteSerializableEventsAsync([written]);
        Assert.Equal(written.Payload, (await store.ReadSerializableEventAsync(written.Id))!.Payload);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RewriteKeepsOneRowPerTag(bool serialized)
    {
        var store = new SqliteEventStore(_dbPath, Domain.EventTypes);
        var written = Ev() with { Tags = ["Student:1", "Student:2"] };
        for (var i = 0; i < 2; i++)
        {
            if (serialized)
                await store.WriteSerializableEventsAsync([written]);
            else
                await store.WriteEventsAsync([written.ToEvent(Domain.EventTypes)]);
        }
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Tag FROM dcb_tags ORDER BY Tag";
        await using var reader = await command.ExecuteReaderAsync();
        var tags = new List<string>();
        while (await reader.ReadAsync()) tags.Add(reader.GetString(0));
        Assert.Equal(["Student:1", "Student:2"], tags);
    }

    [Theory]
    [InlineData("Z")]
    [InlineData("+00:00")]
    public async Task CacheTimesAreUtc(string suffix)
    {
        var store = new SqliteEventStore(_dbPath, Domain.EventTypes);
        await store.SetMetadataAsync(new CacheMetadata { RemoteEndpoint = "test" });
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE dcb_meta SET Value = @time WHERE Key LIKE '%Utc'";
        command.Parameters.AddWithValue("@time", "2026-01-01T00:00:00" + suffix);
        await command.ExecuteNonQueryAsync();
        var metadata = (await store.GetMetadataAsync())!;
        foreach (var time in new[] { metadata.LastSafeWindowUtc!.Value, metadata.CreatedUtc, metadata.UpdatedUtc })
        {
            Assert.Equal(DateTimeKind.Utc, time.Kind);
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), time);
        }
    }

    [Theory]
    [InlineData("Z")]
    [InlineData("+00:00")]
    public async Task ProjectionTimesAreUtc(string suffix)
    {
        var store = new SqliteMultiProjectionStateStore(_dbPath);
        var expected = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var request = new MultiProjectionStateWriteRequest("test", "1", "state", "id", 1, false,
            null, null, 1, 1, "", expected, expected, "test", null);
        using var stream = new MemoryStream([1]);
        await store.UpsertFromStreamAsync(request, stream, 1000);
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE dcb_multi_projection_states SET CreatedAt = @time, UpdatedAt = @time";
        command.Parameters.AddWithValue("@time", "2026-01-01T00:00:00" + suffix);
        await command.ExecuteNonQueryAsync();
        var record = (await store.GetLatestForVersionAsync("test", "1"))!;
        var info = Assert.Single(await store.ListAllAsync());
        foreach (var time in new[] { record.CreatedAt, record.UpdatedAt, info.UpdatedAt })
        {
            Assert.Equal(DateTimeKind.Utc, time.Kind);
            Assert.Equal(expected, time);
        }
    }

    [Theory]
    [InlineData("EventType", "UnregisteredEvent")]
    [InlineData("TagsJson", "not json")]
    [InlineData("PayloadJson", "not json")]
    public async Task ExistingRowThatCannotBeRead_IsAFailure(string column, string value)
    {
        var store = new SqliteEventStore(_dbPath, Domain.EventTypes);
        var written = Ev();
        await store.WriteSerializableEventsAsync([written]);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE dcb_events SET {column} = @value WHERE Id = @id";
            command.Parameters.AddWithValue("@value", value);
            command.Parameters.AddWithValue("@id", written.Id.ToString());
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        if (column == "TagsJson")
        {
            var error = await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReadSerializableEventAsync(written.Id));
            Assert.Equal($"Event not found: {written.Id}", error.Message);
        }
        else
        {
            var row = await store.ReadSerializableEventAsync(written.Id);
            Assert.Equal(column == "PayloadJson" ? Encoding.UTF8.GetBytes(value) : written.Payload, row!.Payload);
        }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReadEventAsync(written.Id));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }
}
