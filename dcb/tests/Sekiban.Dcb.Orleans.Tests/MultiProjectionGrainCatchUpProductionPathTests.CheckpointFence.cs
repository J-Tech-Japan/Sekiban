using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Storage.Checkpoints;
using Sekiban.Dcb.Testing;
using Xunit;

namespace Sekiban.Dcb.Orleans.Tests;

public sealed partial class MultiProjectionGrainCatchUpProductionPathTests
{
    private sealed class FenceStore(InMemoryMultiProjectionStateStore inner) : DelegatingCheckpointStore(inner)
    {
        public List<CheckpointExpectation> Attempts { get; } = [];
        public Func<CheckpointCasOutcome, Task<CheckpointCasOutcome>>? Refetch { get; set; }
        public Func<Task>? BeforeInvalidate { get; set; }
        public bool OmitSlotRecord { get; set; }

        public override async Task<CheckpointSlot> ReadCheckpointSlotAsync(string p, string v, CancellationToken ct = default)
        {
            var slot = await base.ReadCheckpointSlotAsync(p, v, ct);
            return OmitSlotRecord ? slot with { Record = null } : slot;
        }

        public Func<Task>? BeforeUpsert { get; set; }
        public bool FailCreate { get; set; }

        public override async Task<CheckpointCasOutcome> ConditionalUpsertAsync(MultiProjectionStateWriteRequest r,
            Stream s, CheckpointExpectation e, int o, CancellationToken ct = default)
        {
            Attempts.Add(e);
            if (BeforeUpsert != null) await BeforeUpsert();
            if (FailCreate) return CheckpointCasOutcome.ProviderFailed(new IOException());
            var result = await base.ConditionalUpsertAsync(r, s, e, o, ct);
            return Refetch == null ? result : await Refetch(result);
        }

        public override async Task<CheckpointCasOutcome> InvalidateWithTombstoneAsync(
            string p, string v, CheckpointExpectation e, CancellationToken ct = default)
        {
            if (BeforeInvalidate != null) await BeforeInvalidate();
            return await base.InvalidateWithTombstoneAsync(p, v, e, ct);
        }
    }

    private sealed class FenceWriter
    {
        private const string Name = "production-catch-up";
        private readonly InMemoryMultiProjectionStateStore _inner;
        public int RewriteCalls => _host.RewriteCalls;
        public ProductionCatchUpProjectionHostFactory Factory { get; } = new(new ProductionCatchUpProjectionHost());
        public FenceStore Store { get; }
        public MultiProjectionGrain Grain { get; }
        private object Coordinator => GetPrivateField<object>(Grain, "_checkpointMutation");
        public CheckpointSlot? Token => (CheckpointSlot?)Coordinator.GetType().GetProperty("AdoptedSlot")!.GetValue(Coordinator);
        public bool Pending => (bool)Coordinator.GetType().GetProperty("PendingRebuiltCommit")!.GetValue(Coordinator)!;
        private readonly ProductionCatchUpProjectionHost _host = new() { FailInitialStateRead = false, SafeVersion = 1 };

        public FenceWriter(InMemoryMultiProjectionStateStore? inner = null)
        {
            _inner = inner ?? new();
            Store = new(_inner);
            Grain = CreateGrain(new ProductionCatchUpEventStore([0]), _host, checkpointStore: Store,
                state: new MultiProjectionGrainState { ProjectorName = Name, ProjectorVersion = "v1" },
                hostFactory: Factory);
            SetPrivateField(Grain, "_hostIsPristine", false);
        }

        private static MultiProjectionStateWriteRequest Request(string version) =>
            new(Name, version, typeof(SerializableMultiProjectionStateEnvelope).FullName!, "pos", 1, false,
                null, null, 1, 1, "safe", DateTime.UtcNow, DateTime.UtcNow, "test", null);

        public async Task<bool> Save()
        {
            using var stream = new MemoryStream([1]);
            var result = await (Task<PersistAttempt>)InvokePrivate(Grain, "UpsertExternalStateCoordinatedAsync",
                [Request("v1"), stream, GetPrivateField<object>(Grain, "_host"), 100])!;
            return result.IsSuccess && result.Value;
        }

        public Task<CheckpointSlot> Read(string version = "v1") => _inner.ReadCheckpointSlotAsync(Name, version);

        public async Task<CheckpointSlot> Peer(string stage = "rebuilt", string version = "v1")
        {
            var slot = await Read(version);
            if (!slot.Exists)
                slot = (await _inner.ConditionalUpsertAsync(Request(version), new MemoryStream([2]),
                    CheckpointExpectation.Absent, 100)).ResultingSlot!;
            if (stage == "created") return slot;
            if (slot.IsActive)
                slot = (await _inner.InvalidateWithTombstoneAsync(Name, version, CheckpointExpectation.FromSlot(slot))).ResultingSlot!;
            if (stage == "tombstone") return slot;
            return (await _inner.CommitRebuiltAsync(Request(version), new MemoryStream([3]),
                CheckpointExpectation.FromSlot(slot), 100)).ResultingSlot!;
        }

        public void Adopt(CheckpointSlot slot) =>
            Coordinator.GetType().GetMethod(slot.IsActive ? "AdoptActive" : "AdoptTombstone")!.Invoke(Coordinator, [slot]);

        public void AssertLive() => Assert.False(GetPrivateField<FirstQueryCatchUpGate>(Grain, "_firstQueryGate").IsPending);

        public async Task AssertFenced(CheckpointSlot peer)
        {
            Assert.Same(GetPrivateField<object>(Grain, "_host"), GetPrivateField<object>(Grain, "_staleCheckpointHost"));
            Assert.True(GetPrivateField<FirstQueryCatchUpGate>(Grain, "_firstQueryGate").IsPending);
            Assert.Equal(peer, Token);
            Assert.Equal(peer.IsTombstoned, Pending);
            var calls = Store.Attempts.Count;
            Assert.False(await Save());
            Assert.Equal(calls, Store.Attempts.Count);
            Assert.Equal(peer, await Read());
        }
    }

    [Fact]
    public async Task WaitingQueryRejectsStaleHostAfterSameVersionPeerRebuild()
    {
        using var services = CreateNativeRebuildServices();
        var factory = services.GetRequiredService<IProjectionActorHostFactory>();
        var name = ForceFullResumeClusterTests.CountProjector.MultiProjectorName;
        var version = ForceFullResumeClusterTests.CountProjector.MultiProjectorVersion;
        var options = new GeneralMultiProjectionActorOptions
        {
            SafeWindowMs = 0, PersistIntervalSeconds = 0, SkipPersistWhenSafeCheckpointUnchanged = false
        };
        var events = CreateNativeRebuildEvents();
        var host = factory.Create(name, options);
        await host.AddSerializableEventsAsync([events[0]]);
        var store = new InMemoryMultiProjectionStateStore();
        var fence = new FenceStore(store);
        var grain = CreateGrain(new CursorAwareProductionCatchUpEventStore(events), host,
            processedEvents: [events[0]], actorOptions: options, hostFactory: factory, checkpointStore: fence);
        SetPrivateField(grain, "_projectorName", name);
        SetPrivateField(grain, "_grainKey", name);
        SetPrivateField(grain, "_mergedActorOptions", options);
        SetPrivateField(grain, "_hostIsPristine", false);
        SetPrivateField(grain, "_subscriptionResolver", new InProcessSubscriptionResolver());
        SetPrivateField(grain, "_testCatchUpTimer", (Func<IDisposable>)(() => new ManuallyTickedCatchUpTimer(grain)));
        Assert.True(await grain.PersistStateAsync());
        var active = await store.ReadCheckpointSlotAsync(name, version);

        SetActiveCatchUp(grain, new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint));
        var waiting = grain.GetStateAsync(waitForCatchUp: true);
        Assert.False(waiting.IsCompleted);
        var gate = GetPrivateField<FirstQueryCatchUpGate>(grain, "_firstQueryGate");
        Assert.False(gate.IsPending);

        // Rebuild after the timer's store-ahead check, just before its conditional write.
        fence.BeforeUpsert = async () =>
        {
            fence.BeforeUpsert = null;
            var tombstone = await store.InvalidateWithTombstoneAsync(name, version, CheckpointExpectation.FromSlot(active));
            var peer = factory.Create(name, options);
            await peer.AddSerializableEventsAsync(events);
            peer.ForcePromoteAllBufferedEvents();
            using var snapshot = new MemoryStream();
            Assert.True(await peer.WriteSnapshotForPersistenceToStreamAsync(snapshot, false, 1000000, default));
            snapshot.Position = 0;
            var request = new MultiProjectionStateWriteRequest(name, version,
                typeof(SerializableMultiProjectionStateEnvelope).FullName!, events[1].SortableUniqueIdValue,
                2, false, null, null, 2, 2, "safe", DateTime.UtcNow, DateTime.UtcNow, "test", null);
            var rebuilt = await store.CommitRebuiltAsync(request, snapshot,
                CheckpointExpectation.FromSlot(tombstone.ResultingSlot!), 1000000);
            Assert.Equal(CheckpointCasStatus.Committed, rebuilt.Status);
        };

        // The timer's persist loses its CAS while the query is waiting for catch-up.
        await grain.PersistStateAsync();
        Assert.Same(host, GetPrivateField<object>(grain, "_staleCheckpointHost"));
        Assert.True(gate.IsPending);
        SetActiveCatchUp(grain, null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.StartsWith(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, error.Message);

        var state = await grain.GetStateAsync(false);
        Assert.Equal(2, Assert.IsType<ForceFullResumeClusterTests.CountProjector>(state.Payload).Count);
        Assert.False(gate.IsPending);
    }

    [Fact]
    public async Task CheckpointFence_FactoryFailureKeepsOriginalHostBlockedUntilReplacement()
    {
        var writer = new FenceWriter();
        var original = GetPrivateField<object>(writer.Grain, "_host");
        Task<Exception?> ResolveAsync() =>
            (Task<Exception?>)InvokePrivate(writer.Grain, "ResolveRebuildBeforeQueryAsync", [])!;

        Assert.True(await writer.Save());
        var peer = await writer.Peer();
        Assert.True(peer.IsActive);
        Assert.False(await writer.Save());
        await writer.AssertFenced(peer);

        writer.Factory.FailNextCreate = true;
        var failure = await ResolveAsync();
        Assert.False(writer.Factory.FailNextCreate);
        Assert.Same(original, GetPrivateField<object>(writer.Grain, "_host"));
        Assert.False(await writer.Save());
        Assert.Equal(peer, await writer.Read());
        Assert.NotNull(failure);

        Assert.Null(await ResolveAsync());
        Assert.NotSame(original, GetPrivateField<object>(writer.Grain, "_host"));
        Assert.True(await writer.Save());
    }

    [Theory]
    [InlineData("created")]
    [InlineData("tombstone")]
    [InlineData("rebuilt")]
    public async Task CheckpointFence_CreateOnlyRetriesCannotOverwritePeer(string stage)
    {
        var writer = new FenceWriter();
        writer.Store.FailCreate = true;
        Assert.False(await writer.Save());
        writer.AssertLive();
        writer.Store.FailCreate = false;
        var peer = await writer.Peer(stage);
        Assert.False(await writer.Save());
        Assert.Equal(2, writer.Store.Attempts.Count);
        Assert.All(writer.Store.Attempts, e => Assert.True(e.ExpectAbsent));
        await writer.AssertFenced(peer);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("cycle")]
    [InlineData("wrong-key")]
    [InlineData("tombstone")]
    public async Task CheckpointFence_UnverifiedCommitLosesToken(string refetch)
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        writer.Store.Refetch = async outcome => CheckpointCasOutcome.Committed(refetch switch
        {
            "absent" => CheckpointSlot.Absent,
            "cycle" => await writer.Peer(),
            "tombstone" => await writer.Peer("tombstone"),
            _ => await writer.Peer("created", "v2")
        });
        Assert.True(await writer.Save());
        Assert.Null(writer.Token);
        writer.Store.Refetch = null;
        var peer = refetch == "cycle" ? await writer.Read() : await writer.Peer();
        Assert.False(await writer.Save());
        Assert.True(writer.Store.Attempts.Last().ExpectAbsent);
        await writer.AssertFenced(peer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckpointFence_RejectionRefetchDistinguishesStaleActiveFromUnknown(bool staleActive)
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        var held = writer.Token!;
        await writer.Peer("tombstone");
        writer.Store.Refetch = _ => Task.FromResult(CheckpointCasOutcome.Rejected(staleActive ? held : CheckpointSlot.Absent));
        Assert.False(await writer.Save());
        if (staleActive)
        {
            Assert.Same(held, writer.Token);
            writer.AssertLive();
            return;
        }
        Assert.Null(writer.Token);
        Assert.True(GetPrivateField<FirstQueryCatchUpGate>(writer.Grain, "_firstQueryGate").IsPending);
        var old = GetPrivateField<object>(writer.Grain, "_staleCheckpointHost");
        Assert.Null(await (Task<Exception?>)InvokePrivate(writer.Grain, "ResolveRebuildBeforeQueryAsync", [])!);
        Assert.NotSame(old, GetPrivateField<object>(writer.Grain, "_host"));
        writer.Store.Refetch = null;
        var peer = await writer.Peer();
        Assert.False(await writer.Save());
        Assert.True(writer.Store.Attempts.Last().ExpectAbsent);
        await writer.AssertFenced(peer);
    }

    [Fact]
    public async Task CheckpointFence_CompetingRebuildAndLiveRewriteCannotReplaceWinner()
    {
        var writer = new FenceWriter();
        var tomb = await writer.Peer("tombstone");
        writer.Adopt(tomb);
        Assert.False(await writer.Grain.OverwritePersistedStateVersionAsync("v1"));
        Assert.Equal(0, writer.RewriteCalls);
        Assert.Equal(tomb, await writer.Read());
        Assert.True(writer.Pending);
        var peer = await writer.Peer();
        Assert.False(await writer.Save());
        await writer.AssertFenced(peer);
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("rejected")]
    [InlineData("committed")]
    public async Task CheckpointFence_AdminInvalidationRequiresReplay(string race)
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        if (race == "existing") await writer.Peer("tombstone");
        if (race == "rejected") writer.Store.BeforeInvalidate = () => writer.Peer();
        Assert.True(await writer.Grain.DeleteExternalStateAsync());
        await writer.AssertFenced(await writer.Read());
    }

    [Fact]
    public async Task CheckpointFence_ForeignRewritePreservesOwnTokenAcrossPeerCycle()
    {
        var writer = new FenceWriter();
        Assert.True(await writer.Save());
        var held = writer.Token;
        await writer.Peer("tombstone", "v2");
        Assert.False(await writer.Grain.OverwritePersistedStateVersionAsync("v2"));
        Assert.Same(held, writer.Token);
        Assert.False(writer.Pending);
        var target = await writer.Peer("rebuilt", "v2");
        Assert.True(await writer.Grain.OverwritePersistedStateVersionAsync("v2"));
        Assert.Equal(2, writer.RewriteCalls);
        Assert.NotEqual(target.Revision, (await writer.Read("v2")).Revision);
        Assert.Same(held, writer.Token);
        writer.AssertLive();
        var peer = await writer.Peer();
        Assert.False(await writer.Save());
        Assert.False(writer.Store.Attempts.Last().ExpectAbsent);
        await writer.AssertFenced(peer);
    }

    [Fact]
    public async Task CheckpointFence_ActiveWritersAdoptWithoutReplay()
    {
        var store = new InMemoryMultiProjectionStateStore();
        var a = new FenceWriter(store);
        var b = new FenceWriter(store);
        Assert.True(await a.Save());
        b.Adopt(await b.Read());
        foreach (var writer in new[] { a, b, a, b })
        {
            if (writer.Token != await writer.Read())
            {
                Assert.False(await writer.Save());
                Assert.Equal(await writer.Read(), writer.Token);
                writer.AssertLive();
            }
            Assert.True(await writer.Save());
        }
    }

    [Fact]
    public async Task CheckpointFence_UnchangedSaveDoesNotObserveTombstone()
    {
        var writer = new FenceWriter();
        await writer.Grain.PersistStateAsync();
        var held = writer.Token;
        Assert.NotNull(held);
        await writer.Peer("tombstone");
        await writer.Grain.PersistStateAsync();
        Assert.Same(held, writer.Token);
        Assert.Single(writer.Store.Attempts);
        writer.AssertLive();
    }
}
