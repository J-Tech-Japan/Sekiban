using Dapper;
using Dcb.Domain.WithoutResult;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.InMemory;
using Sekiban.Dcb.MaterializedView.Sqlite;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.TestSupport;
using Xunit;

namespace Sekiban.Dcb.MaterializedView.Tests;

public sealed class MvExternalValueTests : IDisposable
{
    private const string Service = "orders";
    private const string Secret = "private-id";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
    private string Connection => $"Data Source={_path};Pooling=False";
    private readonly SimpleEventTypes _types = new();
    private readonly Source _source = new();
    private readonly InMemoryEventStoreFactory _store;
    private readonly SqliteMvRegistryStore _registry;
    private readonly MvOptions _options = new() { ServiceId = Service, SafeWindowMs = 0, MaxConsecutiveFailuresBeforeStop = 2 };
    private readonly View _view = new();
    private readonly CaptureLog<SqliteMvExecutor> _log = new();

    public MvExternalValueTests()
    {
        _types.RegisterEventType<Change>();
        _store = new(_types);
        _registry = new(Connection);
    }

    public void Dispose() => File.Delete(_path);

    private SqliteMvExecutor Executor() => new(_store, _registry, Options.Create(_options), _log, Connection);

    private NativeMvApplyHostFactory Factory(params IMaterializedViewProjector[] views) =>
        new(views, _types, new MvStorageInfoProvider(new(MvDbType.Sqlite, Connection)), _source);

    private IMvApplyHost Host() => Factory(_view).Create(_view.ViewName, 1);

    private SerializableEvent ChangeAt(int n, string id = Secret) => new Event(new Change(n, id),
        SortableUniqueId.Generate(DateTime.UnixEpoch.AddYears(54).AddSeconds(n), Guid.Empty),
        nameof(Change), Guid.NewGuid(), new EventMetadata("test", "test", "test"), []).ToSerializableEvent(_types);

    [Fact]
    public async Task SharedPrefetchScopesReferencesAndRejectsMissingRegistry()
    {
        var pair = ChangeAt(1, "pair").ToEvent(_types);
        var none = ChangeAt(2, "none").ToEvent(_types);
        var prepared = await MvExternalValues.PrepareAsync([pair, none], "test",
            reference => reference.ProviderName == "vault", _source, default);
        var reference = new ExternalValueRef("vault", "pair");
        var values = prepared[pair.SortableUniqueIdValue];
        Assert.True(values.Get(reference).IsPresent);
        Assert.Throws<InvalidOperationException>(() => values.Get(new("other", "shared")));
        Assert.Throws<InvalidOperationException>(() => prepared[none.SortableUniqueIdValue].Get(reference));
        await Assert.ThrowsAsync<MvProviderNotRegisteredException>(() =>
            MvExternalValues.PrepareAsync([pair], "test", _ => true, null, default));
    }

    [Fact]
    public void RetryDoublesCapsAndResetsWithAnIdleFloor()
    {
        var retry = new MvExternalRetry();
        var now = DateTimeOffset.UnixEpoch;
        foreach (var seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            retry.Schedule(now);
            Assert.Equal(now.AddSeconds(seconds), retry.RetryAt);
        }
        retry.Reset();
        Assert.Null(retry.RetryAt);
        retry.Schedule(now);
        Assert.Equal(now.AddSeconds(1), retry.RetryAt);
        retry.Schedule(now, TimeSpan.FromSeconds(10));
        Assert.Equal(now.AddSeconds(10), retry.RetryAt);
        Assert.Equal("External value provider 'vault' is unavailable.",
            MvExternalRetry.UnavailableMessage(new Exception(Secret, Outage())));
    }

    private async Task Seed(params SerializableEvent[] events) =>
        await _store.CreateForService(Service).WriteSerializableEventsAsync(events);

    private async Task<string?> Position(Plain view) =>
        Assert.Single(await _registry.GetEntriesAsync(Service, view.ViewName, 1)).CurrentCheckpointTruth.PositionValue;

    private async Task<int> Rows(Plain view)
    {
        await using var db = new SqliteConnection(Connection);
        return await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {view.Table}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prefetch_precedes_apply_open_and_delete_uses_absent(bool verified)
    {
        var host = Host();
        await Executor().InitializeAsync(host, Service);
        var policy = new Allow();
        if (verified)
        {
            _options.InitializationMode = MvInitializationMode.VerifyAndExecute;
            _options.SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced;
            _options.SqlStatementPolicy = policy;
        }
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        using var open = MvLifecycleTestHooks.PushBeforeApplyOpen(() => _source.Trace.Add("apply open"));
        using var transaction = MvLifecycleTestHooks.PushBeforeApplyTransaction((_, _) =>
        {
            _source.Trace.Add("transaction");
            return Task.CompletedTask;
        });
        Assert.Equal(3, await executor.ApplySerializableEventsAsync(host,
            [ChangeAt(3, "none"), ChangeAt(2), ChangeAt(1)], Service));
        Assert.Equal(3, await Rows(_view));
        Assert.Equal(new[] { "read", "apply open", "transaction" }, _source.Trace.Take(3));
        Assert.Equal(verified ? 1 : 3, _source.Trace.Count(item => item == "transaction"));
        Assert.Single(_source.Reads);
        Assert.Equal([Secret], _source.Reads.Single());
        await executor.ApplySerializableEventsAsync(host, [ChangeAt(4, "deleted")], Service);
        Assert.Equal(0, await Rows(_view));
        if (verified) Assert.True(policy.SawDelete);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("wrapped")]
    [InlineData("omitted")]
    [InlineData("lookup")]
    [InlineData("refs")]
    public async Task Failed_preparation_is_atomic_and_secret_free(string fault)
    {
        var host = Host();
        var executor = Executor();
        await Seed(ChangeAt(1, "none"), ChangeAt(2, fault == "refs" ? "refs" : Secret));
        await executor.InitializeAsync(host, Service);
        _source.Fault = fault;
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.ExternalValueUnavailable, result.Outcome);
        Assert.False(result.IsFailure);
        Assert.True(result.IsRetryable);
        Assert.Equal(0, result.AppliedEvents);
        Assert.Equal("external-value-unavailable", result.ErrorCode);
        Assert.Contains(fault == "refs" ? _view.ViewName : "vault", result.ErrorMessage);
        Assert.DoesNotContain(Secret, result.ErrorMessage);
        Assert.Contains(_log.Messages, message => message.Contains("unavailable"));
        Assert.DoesNotContain(_log.Messages, message => message.Contains(Secret));
        Assert.Null(await Position(_view));
        Assert.Equal(0, await Rows(_view));
        var error = await Assert.ThrowsAsync<ExternalValueUnavailableException>(() =>
            executor.ApplySerializableEventsAsync(host, [ChangeAt(1, "none"), ChangeAt(2, fault == "refs" ? "refs" : Secret)], Service));
        Assert.Null(await Position(_view));
        if (fault == "refs")
        {
            Assert.Equal(new ExternalValueRef(_view.ViewName, "refs"), error.Reference);
            return;
        }
        _source.Fault = null;
        Assert.Equal(2, (await executor.CatchUpOnceAsync(host, Service)).AppliedEvents);
        Assert.Equal(2, await Rows(_view));
    }

    [Fact]
    public async Task Distinct_ids_are_grouped_per_provider_and_filtered_before_resolution()
    {
        var host = Host();
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        var other = _source.Other = new Source("other");
        Assert.Equal(3, await executor.ApplySerializableEventsAsync(host,
            [ChangeAt(1), ChangeAt(2, "pair"), ChangeAt(3, "pair")], Service));
        Assert.Equal([Secret, "pair"], Assert.Single(_source.Reads));
        Assert.Equal(["shared"], Assert.Single(other.Reads));
    }

    [Fact]
    public async Task Invalid_payload_remains_an_ordinary_retryable_failure()
    {
        // The store knows this event type, but the view's deserializer does not.
        var host = new NativeMvApplyHost(_view, new SimpleEventTypes(), MvDbType.Sqlite, _source);
        var executor = Executor();
        await Seed(ChangeAt(1));
        await executor.InitializeAsync(host, Service);
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.RetryableFailure, result.Outcome);
        Assert.Empty(_source.Reads);
        Assert.Null(await Position(_view));
    }

    private static ExternalValueUnavailableException Outage() =>
        new(new("vault", Secret), new Exception(Secret));

    private sealed class FailingStore(Exception error) : InMemoryEventStore, IEventStore, IEventStoreFactory
    {
        public IEventStore CreateForService(string serviceId) => this;

        Task<IEnumerable<SerializableEvent>> IEventStore.ReadAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount) => Task.FromException<IEnumerable<SerializableEvent>>(error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wrapped_read_outage_is_redacted_only_when_classifying(bool classify)
    {
        var error = new NotSupportedException(Secret, Outage());
        var executor = new SqliteMvExecutor(new FailingStore(error), _registry, Options.Create(_options), _log, Connection);
        var host = Host();
        await executor.InitializeAsync(host, Service);
        if (!classify)
        {
            Assert.Same(error, await Assert.ThrowsAsync<NotSupportedException>(() =>
                executor.CatchUpOnceAsync(host, Service)));
            return;
        }

        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.ExternalValueUnavailable, result.Outcome);
        Assert.Equal("external-value-unavailable", result.ErrorCode);
        Assert.True(result.IsRetryable);
        Assert.Equal("External value provider 'vault' is unavailable.", result.ErrorMessage);
        Assert.Contains(result.ErrorMessage, _log.Messages);
        Assert.DoesNotContain(_log.Messages, message => message.Contains(Secret));
        Assert.Empty(_log.Exceptions);
    }

    [Fact]
    public async Task Direct_provider_cancellation_wrapping_outage_is_retryable()
    {
        _source.OnDirectRead = _ => throw new OperationCanceledException(Secret, Outage());
        var host = Host();
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        await Seed(ChangeAt(1, "direct"));
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.ExternalValueUnavailable, result.Outcome);
        Assert.True(result.IsRetryable);
        Assert.DoesNotContain(Secret, result.ErrorMessage);
        Assert.Null(await Position(_view));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancellation_preserves_exception(bool duringApply)
    {
        using var cancellation = new CancellationTokenSource();
        var expected = new OperationCanceledException(Secret, Outage(), cancellation.Token);
        void Cancel(CancellationToken token)
        {
            Assert.Equal(cancellation.Token, token);
            cancellation.Cancel();
            throw expected;
        }
        if (duringApply) _source.OnDirectRead = Cancel;
        else _source.OnRead = Cancel;
        var host = Host();
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        await Seed(ChangeAt(1, duringApply ? "direct" : Secret));
        Assert.Same(expected, await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service, cancellation.Token)));
        Assert.Null(await Position(_view));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_registration_is_permanent_before_any_read(bool noRegistry)
    {
        var host = noRegistry ? new NativeMvApplyHost(_view, _types, MvDbType.Sqlite) : Host();
        await Seed(ChangeAt(1), ChangeAt(2, "missing"));
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.PermanentUnsupported, result.Outcome);
        Assert.Equal("external-value-provider-not-registered", result.ErrorCode);
        Assert.Empty(_source.Reads);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task Native_worker_isolates_views_after_configuration_stop(bool filtered, bool missing, bool classify)
    {
        Plain healthy = filtered ? new View("Healthy", false) : new Plain("Healthy");
        var factory = Factory(_view, healthy);
        var executor = Executor();
        _options.BatchSize = 1;
        _source.Fault = missing ? "missing" : "throw";
        var events = Enumerable.Range(1, 20).Select(i => ChangeAt(i)).ToArray();
        await Seed(events);
        foreach (var view in new[] { _view, healthy })
            await executor.InitializeAsync(factory.Create(view.ViewName, 1), Service);
        var now = DateTimeOffset.UnixEpoch;
        var log = new CaptureLog<MvCatchUpWorker>();
        using var worker = new MvCatchUpWorker(factory, classify ? new ClassifyingExecutor(executor) : executor,
            Options.Create(_options), log) { UtcNow = () => now };
        var calls = 0;
        foreach (var delay in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            var cycle = await worker.RunCatchUpCycleAsync(default);
            Assert.False(cycle.ShouldStop);
            Assert.Null(await Position(_view));
            Assert.Equal(events[2 * calls].SortableUniqueIdValue, await Position(healthy));
            if (missing)
            {
                Assert.False((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
                _source.Fault = null;
                Assert.False((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
                Assert.Equal(events[2].SortableUniqueIdValue, await Position(healthy));
                Assert.Null(await Position(_view));
                Assert.Empty(_source.Reads);
                return;
            }
            Assert.False(cycle.ShouldDelay);
            Assert.Equal(++calls, _source.Reads.Count);
            now = now.AddSeconds(delay).AddTicks(-1);
            var skipped = await worker.RunCatchUpCycleAsync(default);
            Assert.False(skipped.ShouldDelay);
            Assert.Equal(1, skipped.AppliedEvents);
            Assert.Equal(calls, _source.Reads.Count);
            now = now.AddTicks(1);
        }
        Assert.DoesNotContain(log.Messages, message => message.Contains(Secret));
        _source.Fault = null;
        await worker.RunCatchUpCycleAsync(default);
        Assert.Equal(events[0].SortableUniqueIdValue, await Position(_view));
        _source.Fault = "throw";
        await worker.RunCatchUpCycleAsync(default);
        now = now.AddSeconds(1);
        await worker.RunCatchUpCycleAsync(default);
        Assert.Equal(calls + 3, _source.Reads.Count);
        _source.Fault = null;
        now = now.AddSeconds(2);
        for (var i = 1; i < events.Length; i++)
            Assert.False((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
        Assert.Equal(events[^1].SortableUniqueIdValue, await Position(_view));
        Assert.Equal(events.Length, await Rows(_view));
    }

    private sealed class ClassifyingExecutor(IMvExecutor inner) : IMvExecutor
    {
        public Task InitializeAsync(IMvApplyHost host, string? serviceId = null, CancellationToken cancellationToken = default) =>
            inner.InitializeAsync(host, serviceId, cancellationToken);

        public Task<MvCatchUpResult> CatchUpOnceAsync(IMvApplyHost host, string? serviceId = null, CancellationToken cancellationToken = default) =>
            ((IMvOrleansCatchUpExecutor)inner).CatchUpOnceForOrleansAsync(host, serviceId, cancellationToken);

        public Task<int> ApplySerializableEventsAsync(IMvApplyHost host, IReadOnlyList<SerializableEvent> events,
            string? serviceId = null, CancellationToken cancellationToken = default) =>
            inner.ApplySerializableEventsAsync(host, events, serviceId, cancellationToken);
    }

    [Fact]
    public async Task Wrapped_direct_outage_keeps_prior_commit_and_retries_from_failing_event()
    {
        var host = Host();
        var executor = Executor();
        var first = ChangeAt(1);
        var second = ChangeAt(2, "direct");
        await Seed(first, second);
        await executor.InitializeAsync(host, Service);
        _source.Fault = "direct";
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service);
        Assert.Equal(MvCatchUpOutcome.ExternalValueUnavailable, result.Outcome);
        Assert.Equal(0, result.AppliedEvents);
        Assert.DoesNotContain(Secret, result.ErrorMessage);
        Assert.Equal(first.SortableUniqueIdValue, await Position(_view));
        Assert.Equal(1, await Rows(_view));
        _source.Fault = null;
        Assert.Equal(1, (await executor.CatchUpOnceAsync(host, Service)).AppliedEvents);
        Assert.Equal(second.SortableUniqueIdValue, await Position(_view));
        Assert.Equal(2, await Rows(_view));
    }

    [Fact]
    public async Task Worker_preserves_failure_count_across_wrapped_direct_outage()
    {
        var factory = Factory(_view);
        var executor = Executor();
        await Seed(ChangeAt(1, "direct"));
        await executor.InitializeAsync(Host(), Service);
        var now = DateTimeOffset.UnixEpoch;
        var log = new CaptureLog<MvCatchUpWorker>();
        using var worker = new MvCatchUpWorker(factory, executor, Options.Create(_options), log) { UtcNow = () => now };
        _source.Fault = "missing";
        Assert.False((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
        _source.Fault = "direct";
        Assert.False((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
        Assert.DoesNotContain(log.Messages, entry => entry.Contains(Secret));
        _source.Fault = "missing";
        now = now.AddSeconds(1);
        Assert.True((await worker.RunCatchUpCycleAsync(default)).ShouldStop);
    }

    [Fact]
    public async Task Late_registration_with_domain_types_reaches_native_context()
    {
        var services = new ServiceCollection();
        services.AddSingleton(DomainType.GetDomainTypes());
        services.AddSingleton<IEventTypes>(_types);
        services.AddSingleton<IMaterializedViewProjector>(_view);
        services.AddSingleton<IMvStorageInfoProvider>(new MvStorageInfoProvider(new(MvDbType.Sqlite, Connection)));
        services.AddSekibanDcbMaterializedView();
        services.AddSekibanDcbExternalValueProvider("vault", (_, _) => ValueTask.FromResult(ExternalValue.Present("ok")));
        using var sp = services.BuildServiceProvider();
        var host = sp.GetRequiredService<IMvApplyHostFactory>().Create(_view.ViewName, 1);
        var executor = Executor();
        await executor.InitializeAsync(host, Service);
        Assert.Equal(1, await executor.ApplySerializableEventsAsync(host, [ChangeAt(1)], Service));
    }

    private sealed record Change(int Number, string Id) : IEventPayload, IReferencesExternalValues
    {
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => Id switch
        {
            "refs" => throw new InvalidOperationException(Secret),
            "none" => [],
            "missing" => [new("missing", Id)],
            "pair" => [new("vault", Id), new("other", "shared"), new("ignored", Id)],
            _ => [new("vault", Id), new("vault", Id)]
        };
    }

    private class Plain(string name) : IMaterializedViewProjector, IMvSchemaRequirementsProvider
    {
        public string ViewName => name;
        public int ViewVersion => 1;
        public string Table { get; private set; } = "";
        public IReadOnlyList<MvSchemaTableRequirement> GetSchemaRequirements(MvDbType databaseType, IMvTableBindings tables)
        {
            Table = tables.RegisterTable("items").PhysicalName;
            return [new("items", Table, [new("id", MvSchemaTypeFamily.Integer, false)], ["id"])];
        }

        public Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
        {
            Table = ctx.RegisterTable("items").PhysicalName;
            return ctx.ExecuteAsync($"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER NOT NULL PRIMARY KEY)");
        }

        public async Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(Event ev, IMvApplyContext ctx, CancellationToken cancellationToken = default)
        {
            var change = (Change)ev.Payload;
            var external = Assert.IsAssignableFrom<IMvExternalValueContext>(ctx);
            Assert.NotNull(external.Providers);
            if (this is View { Accept: true } && change.Id != "none")
            {
                if (change.Id == "pair")
                {
                    Assert.True(external.Values.Get(new("other", "shared")).IsPresent);
                    Assert.Throws<InvalidOperationException>(() => external.Values.Get(new("ignored", change.Id)));
                }
                var value = change.Id == "direct"
                    ? await external.Providers.Get("vault").GetAsync(Secret, cancellationToken)
                    : external.Values.Get(new("vault", change.Id));
                if (!value.IsPresent)
                    return [new($"DELETE FROM {Table}")];
                Assert.Equal("ok", System.Text.Encoding.UTF8.GetString(value.Bytes.Span));
            }
            else Assert.Throws<InvalidOperationException>(() => external.Values.Get(new("vault", Secret)));
            return [new($"INSERT INTO {Table} (id) VALUES (@id)", new { id = change.Number })];
        }
    }

    private sealed class View(string name = "External", bool accept = true) : Plain(name), IMvExternalValueProjector
    {
        public bool Accept => accept;
        public bool UsesExternalValue(ExternalValueRef reference) => Accept && reference.ProviderName != "ignored";
    }

    private sealed class Source(string name = "vault") : IExternalValueProvider, IExternalValueProviderRegistry
    {
        public Source? Other { get; set; }
        public string ProviderName => name;
        public IReadOnlyCollection<string> ProviderNames => [ProviderName];
        public List<string[]> Reads { get; } = [];
        public List<string> Trace { get; } = [];
        public string? Fault { get; set; }
        public Action<CancellationToken>? OnDirectRead { get; set; }
        public Action<CancellationToken>? OnRead { get; set; }
        public IExternalValueProvider Get(string providerName) => this;
        public bool TryGet(string providerName, out IExternalValueProvider provider)
        {
            if (Other is { } other && providerName == other.ProviderName)
            {
                provider = other;
                return true;
            }
            provider = this;
            if (Fault == "lookup") throw new InvalidOperationException(Secret);
            return providerName == ProviderName && Fault != "missing";
        }

        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken)
        {
            OnDirectRead?.Invoke(cancellationToken);
            return Fault == "direct"
                ? throw new NotSupportedException(Secret, new ExternalValueUnavailableException(new(ProviderName, id), new Exception(Secret)))
                : ValueTask.FromResult(ExternalValue.Present("ok"));
        }

        public ValueTask<IReadOnlyDictionary<string, ExternalValue>> GetManyAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            Trace.Add("read");
            Reads.Add(ids.ToArray());
            OnRead?.Invoke(cancellationToken);
            return ValueTask.FromResult<IReadOnlyDictionary<string, ExternalValue>>(Fault switch
            {
                "throw" => throw new InvalidOperationException(Secret),
                "wrapped" => throw new ExternalValueUnavailableException(new(ProviderName, Secret), new Exception(Secret)),
                "omitted" => new Dictionary<string, ExternalValue>(),
                _ => ids.ToDictionary(id => id, id => id == "deleted" ? ExternalValue.Absent : ExternalValue.Present("ok"))
            });
        }
    }

    private sealed class CaptureLog<T> : ILogger<T>
    {
        public List<Exception> Exceptions { get; } = [];
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) Exceptions.Add(exception);
            Messages.Add(formatter(state, exception) + exception);
        }
    }

    private sealed class Allow : IMvSqlStatementPolicy
    {
        public bool SawDelete { get; private set; }
        public ValueTask<MvSqlPolicyDecision> EvaluateAsync(MvSqlStatementContext context, CancellationToken cancellationToken = default)
        {
            SawDelete |= context.Sql.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
            return ValueTask.FromResult(MvSqlPolicyDecision.Allow());
        }
    }
}
