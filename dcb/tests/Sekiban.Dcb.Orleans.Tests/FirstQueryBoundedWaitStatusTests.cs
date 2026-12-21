using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using System.Text.Json;
using Sekiban.Dcb.Orleans.Grains;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public class FirstQueryBoundedWaitStatusTests
{
    [Fact]
    public void Status_RealOrleansSerializer_RoundTripsAppendedNonDefaultFields()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer<MultiProjectionGrainStatus>>();
        var legacy = new MultiProjectionGrainStatus("test", false, false, "current", 7,
            null, null, 1, 1, 0, false, null, false, true, 2,
            FirstQueryCatchUpPending: true, CatchUpTargetPosition: "target",
            LastBackgroundCatchUpError: "2026-09-30T00:00:00Z: store unavailable");
        Assert.Equal(0, legacy.FallbackChecks);
        Assert.Null(legacy.LastFallbackCheckTime);
        var status = legacy with
        {
            FallbackChecks = 9, FallbackRefreshes = 7, LastFallbackCheckTime = DateTime.UtcNow,
            FallbackAppliedEvents = 5, EventsSkippedBeforeSafeHead = 3
        };
        var restored = serializer.Deserialize(serializer.SerializeToArray(status));
        Assert.NotNull(restored);
        Assert.Equal(status, restored);
        Assert.True(restored.FirstQueryCatchUpPending);
        Assert.Equal("target", restored.CatchUpTargetPosition);
        Assert.Equal(status.LastBackgroundCatchUpError, restored.LastBackgroundCatchUpError);
    }

    [Fact]
    public void Status_SystemTextJson_RoundTripsAllFieldsAndReadsPreFallbackPayload()
    {
        var status = new MultiProjectionGrainStatus("test", true, false, "current", 7,
            null, null, 1, 1, 0, false, null, false, true, 2,
            FirstQueryCatchUpPending: true, CatchUpTargetPosition: "target",
            LastBackgroundCatchUpError: "store unavailable") with
        {
            FallbackChecks = 9, FallbackRefreshes = 7, LastFallbackCheckTime = DateTime.UtcNow,
            FallbackAppliedEvents = 5, EventsSkippedBeforeSafeHead = 3
        };
        Assert.Equal(status, JsonSerializer.Deserialize<MultiProjectionGrainStatus>(JsonSerializer.Serialize(status)));

        var preFallback = JsonSerializer.Deserialize<MultiProjectionGrainStatus>(
            """{"ProjectorName":"old","IsSubscriptionActive":true,"IsCaughtUp":true,"EventsProcessed":4,"CatchUpBatchesProcessed":1,"FirstQueryCatchUpPending":true}""");
        Assert.NotNull(preFallback);
        Assert.Equal("old", preFallback.ProjectorName);
        Assert.Equal(4, preFallback.EventsProcessed);
        Assert.True(preFallback.FirstQueryCatchUpPending);
        Assert.Equal(0, preFallback.FallbackChecks);
        Assert.Null(preFallback.LastFallbackCheckTime);
        Assert.Equal(0, preFallback.EventsSkippedBeforeSafeHead);
    }
}
