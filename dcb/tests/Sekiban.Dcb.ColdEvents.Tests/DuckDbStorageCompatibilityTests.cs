using System.IO.Compression;
using Sekiban.Dcb.Events;

namespace Sekiban.Dcb.ColdEvents.Tests;

public class DuckDbStorageCompatibilityTests
{
    internal static void AssertStorageVersion(string path, ulong expected)
    {
        // The little-endian storage version follows the checksum and DUCK magic.
        using var reader = new BinaryReader(File.OpenRead(path));
        reader.BaseStream.Position = 8;
        Assert.Equal("DUCK"u8.ToArray(), reader.ReadBytes(4));
        Assert.Equal(expected, reader.ReadUInt64());
    }

    private static GZipStream OpenFixture(string name) =>
        new(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"{name}-1.4.4.duckdb.gz")),
            CompressionMode.Decompress);

    [Fact]
    public async Task Reads_segment_written_by_1_4_4()
    {
        await using var stream = OpenFixture("segment");
        var events = new List<SerializableEvent>();
        await new DuckDbColdSegmentFormatHandler().StreamSegmentAsync(stream, null, null, evt =>
        {
            events.Add(evt);
            return ValueTask.CompletedTask;
        }, default);
        var item = Assert.Single(events);
        Assert.Equal("LegacyEvent", item.EventPayloadName);
        Assert.Equal("{\"value\":42}"u8.ToArray(), item.Payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Object_writes_keep_1_4_compatible_storage(bool existing)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.duckdb");
        try
        {
            if (existing)
            {
                await using var input = OpenFixture("objects");
                await using var output = File.Create(path);
                await input.CopyToAsync(output);
            }

            var storage = new DuckDbColdObjectStorage(path);
            Assert.True(await storage.PutAsync("new", [3], null, default));
            if (existing)
            {
                Assert.Equal(new byte[] { 1, 2 }, (await storage.GetAsync("legacy", default))!.Data);
            }

            // 1.4.4 defaulted to 64, explicit v1.4.0 creates version 67.
            AssertStorageVersion(path, existing ? 64UL : 67UL);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
