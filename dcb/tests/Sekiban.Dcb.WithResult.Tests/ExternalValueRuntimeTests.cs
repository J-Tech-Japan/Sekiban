using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
namespace Sekiban.Dcb.Tests.ExternalRuntime;

public class ExternalValueRuntimeTests
{
    private static readonly ExternalValueRef Ref = new("values", "one");
    public sealed record Referenced(bool Clear = false, bool Fail = false) : IEventPayload, IReferencesExternalValues
    {
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => [Ref];
    }
    public sealed record NoRefs : IEventPayload;
    public sealed record ManyRefs(ExternalValueRef[] References) : IEventPayload, IReferencesExternalValues
    {
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => References;
    }
    public sealed record Projection(string Text = "") : IMultiProjectorWithExternalValues<Projection>
    {
        public Projection() : this("") { }
        public static string MultiProjectorName => "runtime-values";
        public static string MultiProjectorVersion => "1";
        public static Projection GenerateInitialPayload() => new();
        public static ResultBoxes.ResultBox<Projection> Project(Projection state, Event ev, List<ITag> tags, DcbDomainTypes domain,
            SortableUniqueId threshold, IExternalValueAccessor values) => ev.Payload is Referenced r
                ? r.Fail ? throw new InvalidOperationException("poison fold") : new Projection(r.Clear ? "" : state.Text + values.GetString(Ref)) : ev.Payload is ManyRefs many ? new Projection(state.Text + string.Concat(many.References.Select(values.GetString)))
                    : new Projection(state.Text + "N");
    }
    private static DcbDomainTypes Domain() => DcbDomainTypesExtensions.Simple(b =>
    {
        b.EventTypes.RegisterEventType<Referenced>();
        b.EventTypes.RegisterEventType<NoRefs>();
        b.EventTypes.RegisterEventType<ManyRefs>();
        b.MultiProjectorTypes.RegisterProjectorWithExternalValues<Projection>();
    });
    private sealed record BrokenRefs : IEventPayload, IReferencesExternalValues
    {
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => throw new FormatException();
    }

    private sealed class BrokenRegistry : IExternalValueProviderRegistry
    {
        public IReadOnlyCollection<string> ProviderNames => [];
        public bool TryGet(string name, out IExternalValueProvider result) => throw new FormatException();
        public IExternalValueProvider Get(string name) => throw new FormatException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparationExceptionsLatchBeforeIo(bool declaration)
    {
        var actor = new GeneralMultiProjectionActor(Domain(), Projection.MultiProjectorName,
            new() { ExternalValueProviders = new BrokenRegistry() });
        var error = await Assert.ThrowsAsync<ExternalValueUnavailableException>(() =>
            actor.AddEventsAsync([Ev(payload: declaration ? new BrokenRefs() : new Referenced())]));
        Assert.IsType<FormatException>(error.InnerException);
        Assert.Equal(declaration ? Projection.MultiProjectorName : Ref.ProviderName, error.Reference.ProviderName);
        Assert.True(Latched(actor));
    }

    private sealed class Registry(params IExternalValueProvider[] providers) : IExternalValueProviderRegistry
    {
        private readonly Dictionary<string, IExternalValueProvider> _providers = providers.ToDictionary(p => p.ProviderName);
        public IReadOnlyCollection<string> ProviderNames => _providers.Keys.ToArray();
        public bool TryGet(string name, out IExternalValueProvider result) => _providers.TryGetValue(name, out result!);
        public IExternalValueProvider Get(string name) => _providers[name];
    }
    private sealed class Provider(string providerName = "values") : IExternalValueProvider
    {
        public InMemoryExternalValueProvider Memory { get; } = new(providerName);
        public string ProviderName => providerName;
        public int Batches;
        public TaskCompletionSource? Entered;
        public TaskCompletionSource? Resume;
        public TaskCompletionSource? SecondEntered;
        public TaskCompletionSource? SecondResume;
        public Exception? Failure;
        public bool Omit;
        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken ct) => Memory.GetAsync(id, ct);
        public async ValueTask<IReadOnlyDictionary<string, ExternalValue>> GetManyAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
        {
            Assert.Equal(CancellationToken.None, ct);
            var batch = Interlocked.Increment(ref Batches);
            if (batch == 2 && SecondEntered is not null)
            {
                SecondEntered.TrySetResult();
                await SecondResume!.Task;
            }
            Entered?.TrySetResult();
            if (Resume is not null) await Resume.Task;
            if (Failure is not null) throw Failure;
            var result = new Dictionary<string, ExternalValue>();
            if (!Omit) foreach (var id in ids) result[id] = await GetAsync(id, ct);
            return result;
        }
    }
    private static Provider Values()
    {
        var p = new Provider(); p.Memory.Set("one", ExternalValue.Present("V")); return p;
    }
    private static GeneralMultiProjectionActor Actor(Provider p) => new(Domain(), Projection.MultiProjectorName,
        new() { ExternalValueProviders = new Registry(p), SafeWindowMs = 60000 });
    private static Event Ev(int offset = 0, IEventPayload? payload = null) => new(payload ?? new Referenced(),
        SortableUniqueId.Generate(DateTime.UtcNow.AddMilliseconds(offset), Guid.NewGuid()),
        (payload ?? new Referenced()).GetType().Name, Guid.NewGuid(), new("", "", ""), []);
    private static async Task<string> Text(GeneralMultiProjectionActor a) => Assert.IsType<Projection>((await a.GetStateAsync()).Payload).Text;
    private static void RequireRebuild(GeneralMultiProjectionActor actor)
    {
        var wrapper = Wrapper(actor);
        wrapper.GetType().GetProperty("RebuildRequiredForTest", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(wrapper, true);
    }

    private static object Wrapper(GeneralMultiProjectionActor a) => typeof(GeneralMultiProjectionActor)
        .GetField("_singleStateAccessor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a)!;
    private static int Count(GeneralMultiProjectionActor a) => (int)Wrapper(a).GetType()
        .GetProperty("RetainedExternalValueEventCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Wrapper(a))!;
    private static bool Latched(GeneralMultiProjectionActor a) => (bool)typeof(GeneralMultiProjectionActor)
        .GetProperty("ExternalValueReloadRequired", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a)!;

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task BothEntriesBatchOnceAndRetainForReplay(bool serializable)
    {
        var p = Values(); var a = Actor(p); var first = Ev(2); var second = Ev(1);
        if (serializable) await a.AddSerializableEventsAsync([first.ToSerializableEvent(Domain().EventTypes), second.ToSerializableEvent(Domain().EventTypes)]);
        else await a.AddEventsAsync([first, second]);
        Assert.Equal(1, p.Batches); Assert.Equal("VV", await Text(a));
        p.Memory.Delete("one");
        await a.AddEventsAsync([Ev(-10000, new NoRefs())]);
        Assert.Equal("NVV", await Text(a));
        Assert.Equal(3, Count(a));
        a.CompactSafeHistory(); Assert.Equal(3, Count(a));
        a.ForcePromoteAllBufferedEvents(); Assert.Equal("NVV", await Text(a)); Assert.Equal(0, Count(a));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)] [InlineData(null)]
    public async Task FailureLatchesAndLaterNoRefBatchCannotApply(bool? cancellation)
    {
        var p = Values(); var a = Actor(p); await a.AddEventsAsync([Ev(-2)]);
        if (cancellation is null) p.Omit = true;
        else p.Failure = cancellation.Value ? new TaskCanceledException("timeout") : new InvalidOperationException("outage");
        var error = await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => a.AddEventsAsync([Ev()]));
        Assert.Equal(Ref, error.Reference); Assert.False(a.IsFaulted); Assert.True(Latched(a));
        p.Failure = null; p.Omit = false;
        var latched = await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => a.AddEventsAsync([Ev(2, new NoRefs())]));
        Assert.Equal(Ref, latched.Reference); Assert.Equal("V", await Text(a));
        Assert.Throws<ExternalValueUnavailableException>(() => a.CompactSafeHistory());
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => a.GetSnapshotAsync());
    }

    [Fact]
    public async Task OrderedAppliesAllowReadsAndFailureRejectsWaitingBatch()
    {
        var p = Values(); var a = Actor(p); await a.AddEventsAsync([Ev(-3)]);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyA = a.AddEventsAsync([Ev(-2)]); await p.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var applyB = a.AddEventsAsync([Ev(-1, new NoRefs())]);
        Assert.Equal("V", await Text(a).WaitAsync(TimeSpan.FromSeconds(5))); Assert.False(applyB.IsCompleted);
        p.Failure = new TaskCanceledException(); p.Resume.SetResult();
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => applyA);
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => applyB);
        Assert.Equal("V", await Text(a));
    }

    [Fact]
    public async Task RestoreDuringResolutionRejectsCommitAndKeepsRestoredState()
    {
        var p = Values(); var a = Actor(p); await a.AddEventsAsync([Ev(-3)]);
        var snapshot = await a.GetSnapshotAsync();
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var apply = a.AddEventsAsync([Ev()]); await p.Entered.Task;
        await a.SetSnapshotAsync(snapshot).WaitAsync(TimeSpan.FromSeconds(5));
        p.Resume.SetResult(); await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => apply);
        Assert.Equal("V", await Text(a)); Assert.True(Latched(a));
    }

    [Fact]
    public async Task FreshSafeHistoryRetainsUntilCompactedAndIncrementalSafeReleases()
    {
        var p = Values(); var a = Actor(p);
        await a.AddEventsAsync([Ev(-90000)]); p.Memory.Delete("one");
        await a.AddEventsAsync([Ev(-100000, new NoRefs())]);
        Assert.Equal("NV", await Text(a)); Assert.Equal(2, Count(a));
        a.CompactSafeHistory(); Assert.Equal(0, Count(a));
        p.Memory.Set("one", ExternalValue.Present("W")); await a.AddEventsAsync([Ev(-80000)]);
        Assert.Equal("NVW", await Text(a)); Assert.Equal(0, Count(a));
    }

    [Fact]
    public async Task PublicationDuringSuspendedCatchUpIsQueued()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await store.WriteSerializableEventsAsync([Ev(-3).ToSerializableEvent(d.EventTypes)]);
        using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var publisher = new Sekiban.Dcb.Testing.InMemoryMultiProjectionEventPublisher(host);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName); await p.Entered.Task;
        var same = host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        var next = Ev(-1); await store.WriteSerializableEventsAsync([next.ToSerializableEvent(d.EventTypes)]);
        await publisher.PublishAsync([(next, Array.Empty<ITag>())]);
        p.Resume.SetResult(); var actor = await creation;
        Assert.Same(actor, await same); Assert.Equal("VV", await Text(actor));
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task DeletionBeforePromotionUsesOriginalValuesThenClearsState()
    {
        var p = Values(); var a = Actor(p); await a.AddEventsAsync([Ev(-5)]);
        p.Memory.Delete("one"); a.ForcePromoteAllBufferedEvents();
        Assert.Equal("V", await Text(a)); Assert.Equal(1, Count(a));
        a.CompactSafeHistory(); Assert.Equal(0, Count(a));
        await a.AddEventsAsync([Ev(0, new Referenced(true))]);
        Assert.Equal("", await Text(a));
    }

    [Fact]
    public async Task CompactKeepsOnlyBufferedValues()
    {
        var p = Values(); var a = Actor(p);
        await a.AddEventsAsync([Ev(-90000), Ev()]); Assert.Equal(2, Count(a));
        a.CompactSafeHistory(); Assert.Equal(1, Count(a)); Assert.Equal("VV", await Text(a));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PoisonCutAppliesPrefixUnlessPreparationFails(bool unavailable)
    {
        var p = Values(); var a = Actor(p); var d = Domain();
        var prefix = Ev(-10).ToSerializableEvent(d.EventTypes);
        var poison = Ev().ToSerializableEvent(d.EventTypes) with { Payload = System.Text.Encoding.UTF8.GetBytes("invalid json") };
        p.Memory.SetUnavailable(unavailable);
        if (unavailable)
        {
            await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => a.AddSerializableEventsAsync([prefix, poison]));
            Assert.False(a.IsFaulted); Assert.Equal("", await Text(a));
            p.Memory.SetUnavailable(false); a = Actor(p);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => a.AddSerializableEventsAsync([prefix, poison]));
        Assert.True(a.IsFaulted); Assert.Equal(poison.Id, a.CurrentFault!.EventId);
        var wrapper = (IDualStateAccessor)Wrapper(a);
        Assert.Equal("V", Assert.IsType<Projection>(wrapper.GetUnsafeProjectorPayload()).Text);
    }

    [Fact]
    public async Task UnknownProviderFaultsRatherThanLatching()
    {
        var p = Values();
        var d = Domain();
        var a = new GeneralMultiProjectionActor(d, Projection.MultiProjectorName,
            new() { ExternalValueProviders = new Registry(new InMemoryExternalValueProvider("other")) });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => a.AddEventsAsync([Ev()]));
        Assert.Contains("values", error.Message); Assert.True(a.IsFaulted); Assert.False(Latched(a));
        Assert.Contains("ExternalValueProviders", Assert.Throws<InvalidOperationException>(() =>
            new GeneralMultiProjectionActor(d, Projection.MultiProjectorName)).Message);
    }

    [Fact]
    public async Task IdleMaintenanceReleasesAndDisposeStopsMaintenance()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        host.MaintenanceInterval = TimeSpan.FromMilliseconds(15); host.ExternalValueActorOptions.SafeWindowMs = 20;
        var a = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        await a.AddEventsAsync([Ev()]); await Until(() => Count(a) == 0);
        await host.DisposeAsync();
        await a.AddEventsAsync([Ev()]); Assert.Equal(1, Count(a));
        await Task.Delay(100); Assert.Equal(1, Count(a));
    }

    [Fact]
    public async Task MaintenanceCanCompactWhileProviderIsSuspended()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        host.MaintenanceInterval = TimeSpan.FromMilliseconds(15); host.ExternalValueActorOptions.SafeWindowMs = 20;
        var a = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        await a.AddEventsAsync([Ev(-1)]);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var apply = a.AddEventsAsync([Ev(100)]); await p.Entered.Task;
        await Until(() => Count(a) == 0); Assert.False(apply.IsCompleted);
        p.Resume.SetResult(); await apply; Assert.Equal("VV", await Text(a));
    }

    [Fact]
    public async Task LiveFailureEvictsAndRecoveryEqualsCompleteRebuild()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var publisher = new Sekiban.Dcb.Testing.InMemoryMultiProjectionEventPublisher(host);
        var old = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        var first = Ev(-10); await store.WriteSerializableEventsAsync([first.ToSerializableEvent(d.EventTypes)]);
        p.Memory.SetUnavailable(true); await publisher.PublishAsync([(first, Array.Empty<ITag>())]);
        Assert.Equal(0, host.ActorCount); Assert.False(old.IsFaulted); Assert.True(Latched(old));
        var next = Ev(0, new NoRefs()); await store.WriteSerializableEventsAsync([next.ToSerializableEvent(d.EventTypes)]);
        await publisher.PublishAsync([(next, Array.Empty<ITag>())]);
        p.Memory.SetUnavailable(false);
        var recovered = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        var rebuilt = Actor(p); await rebuilt.AddSerializableEventsAsync((await store.ReadAllSerializableEventsAsync()).ToList());
        Assert.Equal(await Text(rebuilt), await Text(recovered)); Assert.Equal("VN", await Text(recovered));
        // A waiter holding the evicted instance cannot observe later publications.
        Assert.False(await old.IsSortableUniqueIdReceived(next.SortableUniqueIdValue));
        var remove = typeof(Sekiban.Dcb.Testing.InMemoryObjectAccessor).BaseType!.GetMethod("RemoveActor",
            BindingFlags.NonPublic | BindingFlags.Instance, [typeof(string), typeof(GeneralMultiProjectionActor)])!;
        Assert.False((bool)remove.Invoke(host, [Projection.MultiProjectorName, old])!);
        Assert.Same(recovered, await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName));
    }

    [Fact]
    public async Task ExplicitRebuildAfterCompactionRebuildsBeforeServing()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        var first = Ev(-90000); await store.WriteSerializableEventsAsync([first.ToSerializableEvent(d.EventTypes)]);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var old = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName); old.CompactSafeHistory();
        var late = Ev(-100000, new NoRefs()); await store.WriteSerializableEventsAsync([late.ToSerializableEvent(d.EventTypes)]);
        await old.AddEventsAsync([late]);
        Assert.Equal("V", await Text(old));
        RequireRebuild(old);
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetStateAsync());
        var current = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        Assert.NotSame(old, current); Assert.Equal("NV", await Text(current));
    }

    [Fact]
    public async Task FailedCreationDiscardsQueueAndNextRequestRebuilds()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await store.WriteSerializableEventsAsync([Ev(-1).ToSerializableEvent(d.EventTypes)]);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        p.Memory.SetUnavailable(true);
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName));
        Assert.Equal(0, host.ActorCount); p.Memory.SetUnavailable(false);
        Assert.Equal("V", await Text(await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName)));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task BuilderSucceedsOrReportsProviderFailure(bool unavailable)
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await store.WriteSerializableEventsAsync([Ev(-90000).ToSerializableEvent(d.EventTypes), Ev(-80000).ToSerializableEvent(d.EventTypes)]);
        var builder = new MultiProjectionStateBuilder(new Registry(p), d, store, new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore());
        p.Memory.SetUnavailable(unavailable);
        var result = await builder.BuildProjectorAsync(Projection.MultiProjectorName, new() { Force = true, BatchSize = 1 });
        Assert.Equal(unavailable ? BuildStatus.Failed : BuildStatus.Success, result.Status);
        if (unavailable) Assert.Contains("values", result.Reason);
    }

    [Theory]
    [InlineData(false, false, false)] [InlineData(true, false, false)] [InlineData(true, true, false)]
    [InlineData(true, false, true)] [InlineData(true, true, true)] [InlineData(false, false, true)]
    public void BuilderResolvesFromDI(bool withRegistry, bool withBlob, bool withLogger)
    {
        var d = Domain(); var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(d);
        services.AddSingleton<Sekiban.Dcb.Storage.IEventStore>(new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes));
        services.AddSingleton<Sekiban.Dcb.Storage.IMultiProjectionStateStore>(new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore());
        if (withRegistry) services.AddSingleton<IExternalValueProviderRegistry>(new Registry(Values()));
        if (withBlob) services.AddSingleton<Sekiban.Dcb.Snapshots.IBlobStorageSnapshotAccessor>(new Blob());
        if (withLogger) services.AddSingleton<Microsoft.Extensions.Logging.ILogger<MultiProjectionStateBuilder>>(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiProjectionStateBuilder>.Instance);
        services.AddSingleton<MultiProjectionStateBuilder>();
        using var provider = services.BuildServiceProvider();
        var builder = provider.GetRequiredService<MultiProjectionStateBuilder>();
        var registry = typeof(MultiProjectionStateBuilder).GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(builder);
        Assert.Equal(withRegistry, registry is not null);
    }

    private sealed class Blob : Sekiban.Dcb.Snapshots.IBlobStorageSnapshotAccessor
    {
        public string ProviderName => "test";
        public Task<string> WriteAsync(Stream stream, string name, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public void ExistingConstructorShapesStillUseOriginalRegistryFreePath()
    {
#pragma warning disable CS0618, CS8625 // Existing explicit-null constructor shapes are intentional.
        var d = Domain(); var es = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        using var a = new Sekiban.Dcb.InMemory.InMemoryObjectAccessor(es, d);
        using var b = new Sekiban.Dcb.InMemory.InMemoryObjectAccessor(eventStore: es, domainTypes: d);
        using var c = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(es, d);
        using var x = new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(d, es);
        using var y = new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(d, es, null);
        using var z = new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(d, es, null, null);
        using var named = new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(domainTypes: d, eventStore: es, executedUserProvider: null);
        Assert.Throws<InvalidOperationException>(() => new GeneralMultiProjectionActor(d, Projection.MultiProjectorName, null));
        foreach (var executor in new[] { x, y, z, named })
        {
            var accessor = (Sekiban.Dcb.InMemory.InMemoryObjectAccessor)executor.GetType()
                .GetField("_accessor", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(executor)!;
            Assert.Null(accessor.ExternalValueActorOptions.ExternalValueProviders);
        }
        Assert.Null(a.ExternalValueActorOptions.ExternalValueProviders);
#pragma warning restore CS0618, CS8625
    }

    public sealed record Mutable : IMultiProjectorWithExternalValues<Mutable>, IMutatesProjectionInput
    {
        public static string MultiProjectorName => "mutable-external";
        public static string MultiProjectorVersion => "1";
        public static Mutable GenerateInitialPayload() => new();
        public static ResultBoxes.ResultBox<Mutable> Project(Mutable state, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => state;
    }
    public sealed record SelfDual : IMultiProjectorWithExternalValues<SelfDual>, ISafeAndUnsafeStateAccessor<SelfDual>
    {
        public static string MultiProjectorName => "self-dual-external";
        public static string MultiProjectorVersion => "1";
        public static SelfDual GenerateInitialPayload() => new();
        public static ResultBoxes.ResultBox<SelfDual> Project(SelfDual state, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => state;
        public int SafeVersion => 0;
        public SafeProjection<SelfDual> GetSafeProjection(SortableUniqueId threshold, DcbDomainTypes domain) => throw new NotImplementedException();
        public UnsafeProjection<SelfDual> GetUnsafeProjection(DcbDomainTypes domain) => throw new NotImplementedException();
        public ISafeAndUnsafeStateAccessor<SelfDual> ProcessEvent(Event ev, SortableUniqueId threshold, DcbDomainTypes domain) => this;
    }

    [Fact]
    public void MutableAndSelfDualValuePayloadsAreRejected()
    {
        var d = DcbDomainTypesExtensions.Simple(b =>
        {
            b.MultiProjectorTypes.RegisterProjectorWithExternalValues<Mutable>();
            b.MultiProjectorTypes.RegisterProjectorWithExternalValues<SelfDual>();
        });
        foreach (var name in new[] { Mutable.MultiProjectorName, SelfDual.MultiProjectorName })
            Assert.Contains(name, Assert.Throws<NotSupportedException>(() => new GeneralMultiProjectionActor(d, name,
                new() { ExternalValueProviders = new Registry(Values()) })).Message);
    }

    [Fact]
    public async Task EquivalenceAgreesWithRealRuntimeBeforeAndAfterDeletion()
    {
        var p = Values(); var a = Actor(p); var d = Domain();
        var first = Ev(-10); var deletion = Ev(0, new Referenced(true));
        ExternalValueDeletionEquivalence.AssertEquivalent<Projection>([first], deletion, [Ref],
            new Dictionary<ExternalValueRef, ExternalValue> { [Ref] = ExternalValue.Present("V") }, d);
        await a.AddEventsAsync([first]); p.Memory.Delete("one"); await a.AddEventsAsync([deletion]);
        var rebuilt = Actor(p); await rebuilt.AddEventsAsync([first, deletion]);
        Assert.Equal(await Text(rebuilt), await Text(a)); Assert.Equal("", await Text(a));
    }

    [Fact]
    public async Task OrderedSuccessfulBatchesCommitInArrivalOrder()
    {
        var p = Values(); var a = Actor(p);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = a.AddEventsAsync([Ev(-10)]); await p.Entered.Task;
        var second = a.AddEventsAsync([Ev(0, new NoRefs())]);
        Assert.False(second.IsCompleted); Assert.Equal("", await Text(a));
        p.Resume.SetResult(); await Task.WhenAll(first, second);
        Assert.Equal("VN", await Text(a));
    }

    [Fact]
    public async Task OldActorStrictWaitTimesOutAfterEviction()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var old = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        var next = Ev(-90000); await store.WriteSerializableEventsAsync([next.ToSerializableEvent(d.EventTypes)]);
        p.Memory.SetUnavailable(true);
        await new Sekiban.Dcb.Testing.InMemoryMultiProjectionEventPublisher(host).PublishAsync([(next, Array.Empty<ITag>())]);
        p.Memory.SetUnavailable(false);
        var current = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        Assert.True(await current.IsSortableUniqueIdReceived(next.SortableUniqueIdValue));
        // Exercise the same wait policy as strict queries, using a deterministic advancing clock.
        var policyType = typeof(GeneralMultiProjectionActor).Assembly.GetType("Sekiban.Dcb.Common.SortableUniqueIdWaitPolicy")!;
        var clock = new WaitClock();
        Func<TimeSpan, CancellationToken, Task> delay = (duration, _) => { clock.Advance(duration); return Task.CompletedTask; };
        var policy = Activator.CreateInstance(policyType, BindingFlags.NonPublic | BindingFlags.Instance, null,
            [clock, delay], null)!;
        var method = policyType.GetMethod("WaitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var parameters = method.GetParameters();
        Func<CancellationToken, Task<bool>> probe = _ => old.IsSortableUniqueIdReceived(next.SortableUniqueIdValue);
        var wait = (Task)method.Invoke(policy, [next.SortableUniqueIdValue, Enum.ToObject(parameters[1].ParameterType, 0),
            Enum.Parse(parameters[2].ParameterType, "Strict"), probe, null, CancellationToken.None])!;
        await wait;
        var result = wait.GetType().GetProperty("Result")!.GetValue(wait)!;
        Assert.True((bool)result.GetType().GetProperty("TimedOut", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(result)!);
    }
    private sealed class WaitClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan duration) { _now += duration; _timestamp += duration.Ticks; }
    }

    [Fact]
    public async Task DistinctRefsAreGroupedIntoOneCallPerProviderPerBatch()
    {
        var one = Values(); var two = new Provider("second");
        one.Memory.Set("two", ExternalValue.Present("W")); two.Memory.Set("one", ExternalValue.Present("X"));
        var a = new GeneralMultiProjectionActor(Domain(), Projection.MultiProjectorName,
            new() { ExternalValueProviders = new Registry(one, two) });
        await a.AddEventsAsync([Ev(0, new ManyRefs([Ref, Ref, new("values", "two"), new("second", "one")])), Ev(1)]);
        Assert.Equal(1, one.Batches); Assert.Equal(1, two.Batches);
        Assert.Equal(2, one.Memory.ReadCount); Assert.Equal(1, two.Memory.ReadCount);
        Assert.Equal("VVWXV", await Text(a));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task BuilderBatchLoopCompactsAndRejectsRebuild(bool rebuild)
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        var a = Actor(p);
        if (rebuild)
        {
            await a.AddEventsAsync([Ev(-80000)]); a.CompactSafeHistory();
            RequireRebuild(a);
        }
        await store.WriteSerializableEventsAsync([Ev(-90000).ToSerializableEvent(d.EventTypes)]);
        var builder = new MultiProjectionStateBuilder(new Registry(p), d, store, new Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore());
        var loop = typeof(MultiProjectionStateBuilder).GetMethod("ProcessEventsToSafeWindowAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task<long>)loop.Invoke(builder, [a, null, new MultiProjectionBuildOptions { BatchSize = 1 }, CancellationToken.None])!;
        if (rebuild) await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        else
        {
            Assert.Equal(1L, await task); Assert.Equal(0, Count(a));
            Assert.True((bool)Wrapper(a).GetType().GetField("_useIncrementalSafePromotion", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Wrapper(a))!);
        }
    }

    [Fact]
    public async Task FailedPreparationDoesNotAdvanceCatchUpOrObservedLag()
    {
        var p = Values(); var a = new GeneralMultiProjectionActor(Domain(), Projection.MultiProjectorName,
            new() { ExternalValueProviders = new Registry(p), EnableDynamicSafeWindow = true });
        p.Memory.SetUnavailable(true);
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(() => a.AddEventsAsync([Ev(-90000)], false, EventSource.Stream));
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Assert.True((bool)typeof(GeneralMultiProjectionActor).GetField("_isCatchedUp", flags)!.GetValue(a)!);
        Assert.Equal(0d, typeof(GeneralMultiProjectionActor).GetField("_observedLagMs", flags)!.GetValue(a));
    }

    [Fact]
    public async Task RegistryFirstExecutorOwnsAndDisposesItsAccessor()
    {
#pragma warning disable CS0618
        var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await store.WriteSerializableEventsAsync([Ev(-90000).ToSerializableEvent(d.EventTypes)]);
        foreach (var executor in new[]
        {
            new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(new Registry(Values()), d, store),
            new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(new Registry(Values()), d, store, null),
            new Sekiban.Dcb.InMemory.InMemoryDcbExecutor(new Registry(Values()), d, store, null!, null)
        })
        {
            var accessor = (Sekiban.Dcb.InMemory.InMemoryObjectAccessor)executor.GetType()
                .GetField("_accessor", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(executor)!;
            Assert.Equal("V", await Text(await accessor.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName)));
            await executor.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => accessor.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName));
        }
#pragma warning restore CS0618
    }

    [Fact]
    public async Task FailedOrderedPublicationsRebuildBothDeliveredBatches()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var old = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        var publisher = new Sekiban.Dcb.Testing.InMemoryMultiProjectionEventPublisher(host);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Ev(-10); await store.WriteSerializableEventsAsync([first.ToSerializableEvent(d.EventTypes)]);
        var firstPublish = publisher.PublishAsync([(first, Array.Empty<ITag>())]); await p.Entered.Task;
        var second = Ev(0, new NoRefs()); await store.WriteSerializableEventsAsync([second.ToSerializableEvent(d.EventTypes)]);
        var secondPublish = publisher.PublishAsync([(second, Array.Empty<ITag>())]);
        Assert.False(secondPublish.IsCompleted); Assert.Equal("", await Text(old));
        p.Failure = new TaskCanceledException(); p.Resume.SetResult(); await Task.WhenAll(firstPublish, secondPublish);
        Assert.Equal("", await Text(old)); Assert.True(Latched(old));
        p.Failure = null;
        var current = await host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName);
        Assert.Equal("VN", await Text(current));
    }

    [Fact]
    public async Task PublicationsWhileDrainingCreationQueueAreAlsoDrained()
    {
        var p = Values(); var d = Domain(); var store = new Sekiban.Dcb.Testing.InMemoryEventStore(d.EventTypes);
        await store.WriteSerializableEventsAsync([Ev(-20).ToSerializableEvent(d.EventTypes)]);
        await using var host = new Sekiban.Dcb.Testing.InMemoryObjectAccessor(new Registry(p), store, d);
        var publisher = new Sekiban.Dcb.Testing.InMemoryMultiProjectionEventPublisher(host);
        p.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        p.SecondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously); p.SecondResume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = host.GetActorAsync<GeneralMultiProjectionActor>(Projection.MultiProjectorName); await p.Entered.Task;
        var second = Ev(-10); await store.WriteSerializableEventsAsync([second.ToSerializableEvent(d.EventTypes)]);
        await publisher.PublishAsync([(second, Array.Empty<ITag>())]); p.Resume.SetResult(); await p.SecondEntered.Task;
        var third = Ev(0, new NoRefs()); await store.WriteSerializableEventsAsync([third.ToSerializableEvent(d.EventTypes)]);
        await publisher.PublishAsync([(third, Array.Empty<ITag>())]);
        p.SecondResume.SetResult(); var actor = await creation;
        Assert.Equal("VVN", await Text(actor)); Assert.Equal(1, host.ActorCount);
    }

    [Fact]
    public async Task DuplicateCannotReplaceRetainedValues()
    {
        var p = Values(); var a = Actor(p); var ev = Ev(0);
        await a.AddEventsAsync([ev]); p.Memory.Delete("one");
        await a.AddEventsAsync([ev]); await a.AddEventsAsync([Ev(-10000, new NoRefs())]);
        Assert.Equal("NV", await Text(a)); Assert.Equal(2, Count(a));
    }

    [Fact]
    public async Task FailedRepairDoesNotReleaseRetainedValues()
    {
        var p = Values(); var a = Actor(p);
        await a.AddEventsAsync([Ev(-80000)]);
        await a.AddEventsAsync([Ev(-90000, new Referenced(Fail: true))]);
        Assert.Equal(2, Count(a));
        Assert.Throws<InvalidOperationException>(() => a.CompactSafeHistory());
        Assert.Equal(2, Count(a)); Assert.True(a.IsFaulted);
    }

    [Fact]
    public async Task InternalValuePathRejectsUndeclaredReferences()
    {
        var a = Actor(Values()); await a.GetStateAsync();
        var wrapper = Wrapper(a);
        var processor = wrapper.GetType().Assembly.GetType("Sekiban.Dcb.ExternalValues.IExternalValueEventProcessor")!;
        var error = Assert.Throws<TargetInvocationException>(() => processor.GetMethod("ProcessEventWithValues")!.Invoke(wrapper,
            [Ev(), SortableUniqueId.MinValue, Domain(), new Dictionary<ExternalValueRef, ExternalValue>()]));
        Assert.Contains("did not declare", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
    }

    [Fact]
    public async Task SyncStateEntryDoesNotDeadlockAsyncSnapshotOnCallerContext()
    {
        var a = Actor(Values()); await a.AddEventsAsync([Ev()]);
        var entered = new TaskCompletionSource<Task<Sekiban.Dcb.Snapshots.SerializableMultiProjectionStateEnvelope>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NonPumpingContext());
            try
            {
                var snapshot = a.BuildSnapshotEnvelopeAsync(blobAccessor: new DelayedBlob(), offloadThresholdBytes: 1);
                a.ForcePromoteBufferedEvents();
                entered.SetResult(snapshot);
            }
            catch (Exception error) { entered.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        var snapshotTask = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await snapshotTask).IsOffloaded);
    }
    private sealed class NonPumpingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) { }
    }
    private sealed class DelayedBlob : Sekiban.Dcb.Snapshots.IBlobStorageSnapshotAccessor
    {
        public string ProviderName => "delayed";
        public async Task<string> WriteAsync(Stream stream, string name, CancellationToken ct = default)
        {
            await Task.Delay(20, ct);
            return "snapshot";
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
