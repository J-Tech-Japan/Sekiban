using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Dapper;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dcb.Domain.WithoutResult.Weather;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MaterializedView.MySql;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.MaterializedView.Sqlite;
using Sekiban.Dcb.MaterializedView.SqlServer;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
using Xunit;
using Row = Dcb.Domain.WithoutResult.MaterializedViews.WeatherForecastUnsafeRow;
using Outcome = Sekiban.Dcb.MaterializedView.UnsafeWindowMvApplyOutcome;

namespace Sekiban.Dcb.MaterializedView.MultiProvider.Tests;

[Collection(nameof(PostgresMvCollection))]
public sealed class PostgresExternalTests(PostgresMvFixture fixture) : WindowExternalTests(fixture);

[Collection(nameof(MySqlMvCollection))]
public sealed class MySqlExternalTests(MySqlMvFixture fixture) : WindowExternalTests(fixture);

[Collection(nameof(SqlServerMvCollection))]
public sealed class SqlServerExternalTests(SqlServerMvFixture fixture) : WindowExternalTests(fixture);

[Collection(nameof(SqliteMvCollection))]
public sealed class SqliteExternalTests(SqliteMvFixture fixture) : WindowExternalTests(fixture);

public abstract class WindowExternalTests(MultiProviderFixtureBase fixture) : IAsyncLifetime
{
    private static readonly ITag Shared = new WeatherForecastTag(Guid.NewGuid());
    private readonly SimpleEventTypes _types = new();
    private readonly Vault _vault = new();
    private readonly Personal _view = new();
    private Testing.InMemoryEventStore _store = null!;
    private IWeatherWindowHarness _window = null!;
    private DbConnection _db = null!;
    private string Safe => _window.SafeTable;
    private string Pending => _window.UnsafeTable;
    private string Checkpoint => Safe[..^5] + "_checkpoint";
    private string Connection => fixture.ConnectionStringForTests;

    private IWeatherWindowHarness Create(IUnsafeWindowMvProjector<Row> view) => fixture switch
    {
        PostgresMvFixture => new PostgresUnsafeWindowHarness(Connection, fixture, view, 256, _store, _types, _vault),
        MySqlMvFixture => new MySqlUnsafeWindowHarness(Connection, fixture, view, 256, _store, _types, _vault),
        SqlServerMvFixture => new SqlServerUnsafeWindowHarness(Connection, fixture, view, 256, _store, _types, _vault),
        _ => new SqliteUnsafeWindowHarness(Connection, fixture, view, 256, _store, _types, _vault)
    };

    public async Task InitializeAsync()
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage ?? "Database unavailable");
        _types.RegisterEventType<Change>();
        _store = new(_types);
        _window = Create(_view);
        await _window.ResetTablesAsync();
        _db = await _window.OpenConnectionAsync();
    }

    public async Task DisposeAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
        if (_window is not null) await _window.DisposeAsync();
    }

    private sealed record Change(string Key, string Action, string Provider, string Id)
        : IEventPayload, IReferencesExternalValues
    {
        public ExternalValueRef Reference => new(Provider, Id);
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => [Reference, new("filtered", Id)];
    }

    private static Event At(int n, string action = "copy", string key = "a", string provider = "vault") =>
        new(new Change(key, action, provider, $"private-{n}"),
            SortableUniqueId.Generate(DateTime.UnixEpoch.AddYears(54).AddSeconds(n), Guid.Empty),
            nameof(Change), Guid.NewGuid(), new EventMetadata("test", "test", "test"), [Shared.GetTag()]);

    private sealed class Vault : IExternalValueProviderRegistry, IExternalValueProvider
    {
        public string ProviderName => "vault";
        public IReadOnlyCollection<string> ProviderNames => [ProviderName];
        public readonly ConcurrentQueue<string[]> Reads = new();
        public readonly ConcurrentQueue<long> Resolutions = new();
        public int FailAt = int.MaxValue;
        public bool Unregister;
        public bool Deleted;
        public bool TryGet(string providerName, out IExternalValueProvider provider)
        {
            Resolutions.Enqueue(Stopwatch.GetTimestamp());
            provider = this;
            return providerName == ProviderName && !(Unregister && Resolutions.Count >= FailAt);
        }

        public IExternalValueProvider Get(string name) => TryGet(name, out var provider) ? provider : throw new KeyNotFoundException();
        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken ct) =>
            ValueTask.FromResult(Deleted ? ExternalValue.Absent : ExternalValue.Present("personal-" + id));

        public ValueTask<IReadOnlyDictionary<string, ExternalValue>> GetManyAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
        {
            Reads.Enqueue(ids.ToArray());
            if (Reads.Count >= FailAt) throw new TimeoutException("private");
            return ValueTask.FromResult<IReadOnlyDictionary<string, ExternalValue>>(
                ids.ToDictionary(id => id, id => GetAsync(id, ct).Result));
        }
    }

    private abstract class Projection
    {
        public abstract string ViewName { get; }
        public int ViewVersion => 1;
        public TimeSpan SafeWindow => TimeSpan.FromMinutes(-1);
        public UnsafeWindowMvSchema Schema { get; } = new WeatherForecastUnsafeWindowMvV1().Schema;
        public IReadOnlyList<ITag> TagsForProjectionKey(string key) => [Shared];
        public string? GetProjectionKey(Event ev) => ev.Payload is Change { Action: not "ignore" } change ? change.Key : null;
        protected static Outcome Write(string key, string text) => new Outcome.Upsert(key,
            new Row { ForecastId = Guid.Empty, Location = text, ForecastDate = new DateOnly(2024, 1, 1) });
    }

    private sealed class Ordinary : Projection, IUnsafeWindowMvProjector<Row>
    {
        public override string ViewName => "OrdinaryWindow";
        public Outcome Apply(Row? row, Event ev) => Write(GetProjectionKey(ev)!, "ordinary");
    }

    private sealed class Personal : Projection, IUnsafeWindowMvExternalValueProjector<Row>
    {
        public override string ViewName => "PersonalWindow";
        public Action? BeforeFold;
        public readonly List<string> Folded = [];
        public bool UsesExternalValue(ExternalValueRef reference) => reference.ProviderName != "filtered";
        public Outcome Apply(Row? row, Event ev, IExternalValueAccessor values)
        {
            BeforeFold?.Invoke();
            var change = (Change)ev.Payload;
            var value = values.Get(change.Reference);
            Folded.Add(change.Action);
            return change.Action switch
            {
                "delete" => new Outcome.Delete(change.Key),
                "erase" => new Outcome.Erase(change.Key),
                "redact" => Write(change.Key, "redacted"),
                "noop" => new Outcome.NoChange(),
                "touch" => Write(change.Key, row?.Location ?? "clean"),
                "filtered" => Write(change.Key, values.Get(new("filtered", change.Id)).ToString()!),
                _ => Write(change.Key, value.IsPresent ? Encoding.UTF8.GetString(value.Bytes.Span) : "absent")
            };
        }
    }

    private Task Append(params Event[] events) => _store.WriteEventsAsync(events);
    private Task<int> Stream() => _window.CatchUpOnceAsync(default);
    private Task<int> Promote() => _window.PromoteOnceAsync(default);
    private Task<int> Count(string table) => _db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {table}");
    private Task<string> Location(string table) => _db.QuerySingleAsync<string>($"SELECT location FROM {table}");
    private Task<string> Resume() => _db.QuerySingleAsync<string>($"SELECT _last_sortable_unique_id FROM {Checkpoint}");

    [SkippableFact]
    public async Task StreamOutageAndRecoveryThenChangedValueOnPromotion()
    {
        await Append(At(1));
        _vault.FailAt = 1;
        var before = await Resume();
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(Stream);
        Assert.Equal(before, await Resume());
        Assert.Equal(0, await Count(Pending));
        _vault.FailAt = int.MaxValue;
        Assert.Equal(1, await Stream());
        Assert.Equal("personal-private-1", await Location(Pending));
        _vault.Deleted = true;
        Assert.Equal(1, await Promote());
        Assert.Equal("absent", await Location(Safe));
    }

    [SkippableFact]
    public async Task IgnoredAndFilteredReferencesDoNotStall()
    {
        await Append(At(1, "ignore", provider: "missing"), At(2, "ignore"));
        _vault.FailAt = 1;
        Assert.Equal(2, await Stream());
        Assert.Empty(_vault.Resolutions);
        _vault.FailAt = int.MaxValue;
        await Append(At(3));
        Assert.Equal(1, await Stream());
        Assert.Equal(1, await Promote());
        Assert.Equal("personal-private-3", await Location(Safe));
        await Append(At(4, "filtered"));
        await Assert.ThrowsAsync<InvalidOperationException>(Stream);
    }

    [SkippableFact]
    public async Task ConfigurationAndDirectApplyAreRejected()
    {
        var ev = At(1, provider: "unknown");
        await Append(ev);
        await Assert.ThrowsAsync<MvProviderNotRegisteredException>(Stream);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _window.ApplyEventDirectlyAsync(ev, default));
        Assert.Empty(_vault.Reads);
    }

    [SkippableFact]
    public async Task DeleteRollsBackBatchAndIsRejectedInReplay()
    {
        await Append(At(1), At(2, "delete"));
        Assert.Contains("Erase", (await Assert.ThrowsAsync<InvalidOperationException>(Stream)).Message);
        Assert.Equal(0, await Count(Pending));
        _store.Clear();
        await Append(At(3));
        await Stream();
        await Append(At(2, "delete"));
        Assert.Contains("Erase", (await Assert.ThrowsAsync<InvalidOperationException>(Promote)).Message);
        Assert.Equal(1, await Count(Pending));
    }

    [SkippableFact]
    public async Task SecondKeyOutageRollsBackWholeRound()
    {
        await Append(At(1), At(2, key: "b"));
        Assert.Equal(2, await Stream());
        _vault.FailAt = 3;
        await Assert.ThrowsAsync<ExternalValueUnavailableException>(Promote);
        Assert.Equal(0, await Count(Safe));
        Assert.Equal(2, await Count(Pending));
        _vault.FailAt = int.MaxValue;
        Assert.Equal(2, await Promote());
        Assert.Equal(2, await Count(Safe));
    }

    private sealed class Contention : DbException
    {
        public override string SqlState => "40001";
    }

    [SkippableFact]
    public async Task StreamRetryReusesBatchAndPromotionRetryRecollects()
    {
        await Append(At(1), At(3, "noop"));
        _view.BeforeFold = () =>
        {
            _view.BeforeFold = null;
            throw new Contention();
        };
        Assert.Equal(2, await Stream());
        Assert.Equal(2, Assert.Single(_vault.Reads).Length);
        _view.BeforeFold = () =>
        {
            _view.BeforeFold = null;
            _store.WriteEventsAsync([At(2)]).GetAwaiter().GetResult();
            throw new Contention();
        };
        Assert.Equal(1, await Promote());
        Assert.Equal(3, _vault.Reads.Count);
        Assert.DoesNotContain("private-2", _vault.Reads.ElementAt(1));
        Assert.Contains("private-2", _vault.Reads.Last());
        Assert.Equal("personal-private-2", await Location(Safe));
    }

    [SkippableTheory]
    [InlineData("erase", false)]
    [InlineData("erase", true)]
    [InlineData("redact", false)]
    public async Task DeletionWhilePresentSurvivesLaterRebuild(string action, bool late)
    {
        await Append(At(1), At(3, "noop"));
        await Stream();
        await Promote();
        Assert.Equal("personal-private-1", await Location(Safe));
        var deletion = At(late ? 2 : 4, action);
        await Append(deletion);
        if (late)
        {
            await Append(At(4, "ignore")); // Advance the resume ceiling past the mirrored safe row.
            // Redeliver from before the delayed event to exercise the stream ordering guard.
            await _db.ExecuteAsync($"UPDATE {Checkpoint} SET _last_sortable_unique_id=@p", new { p = At(1).SortableUniqueIdValue });
        }
        _view.Folded.Clear();
        await Stream();
        if (late)
        {
            Assert.Empty(_view.Folded);
            Assert.True(await _db.QuerySingleAsync<bool>($"SELECT _needs_rebuild FROM {Pending}"));
            Assert.Equal(1, await Promote());
            Assert.Contains("private-1", _vault.Reads.Last());
        }
        else if (action == "redact")
        {
            Assert.Equal("redacted", await Location(Pending));
            Assert.Equal(1, await Promote());
        }
        Assert.Contains(action, _view.Folded);
        Assert.Equal(0, await Count(Pending));
        if (action == "erase")
        {
            Assert.Equal(0, await Count(Safe));
            Assert.Equal(deletion.SortableUniqueIdValue, await _db.QuerySingleAsync<string>(
                $"SELECT _last_sortable_unique_id FROM {Safe[..^5]}_tombstone"));
        }
        else Assert.Equal("redacted", await Location(Safe));

        _vault.Deleted = true;
        await Append(At(5, "touch"));
        await Stream();
        await _db.ExecuteAsync($"UPDATE {Pending} SET _needs_rebuild=@flag", new { flag = true });
        _view.Folded.Clear();
        Assert.Equal(1, await Promote());
        Assert.Contains("touch", _view.Folded);
        Assert.Equal(action == "erase" ? "clean" : "redacted", await Location(Safe));
        if (action == "erase") Assert.DoesNotContain("private-1", _vault.Reads.Last());
        else Assert.Contains("redact", _view.Folded);
    }

    private sealed class Other : IUnsafeWindowMvProjector<object>
    {
        public string ViewName => "OtherWindow";
        public int ViewVersion => 1;
        public TimeSpan SafeWindow => TimeSpan.Zero;
        public UnsafeWindowMvSchema Schema => new WeatherForecastUnsafeWindowMvV1().Schema;
        public string? GetProjectionKey(Event ev) => null;
        public IReadOnlyList<ITag> TagsForProjectionKey(string projectionKey) => [];
        public Outcome Apply(object? current, Event ev) => new Outcome.NoChange();
    }

    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(250);
    private readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Error)> _logs = new();

    private sealed class Capture<T>(WindowExternalTests owner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter) => owner._logs.Enqueue((level, formatter(state, error), error));
    }

    private IServiceCollection Services(bool registry)
    {
        var services = new ServiceCollection();
        services.AddSingleton<WindowExternalTests>(this);
        services.AddSingleton(typeof(ILogger<>), typeof(Capture<>));
        services.AddSingleton<IEventStore>(_store);
        services.AddSingleton<IEventTypes>(_types);
        if (registry) services.AddSingleton<IExternalValueProviderRegistry>(_vault);
        return services;
    }

    private void Add<T, TRow>(IServiceCollection services, string? connection = null)
        where T : class, IUnsafeWindowMvProjector<TRow> where TRow : class, new()
    {
        var cs = connection ?? Connection;
        switch (fixture)
        {
            case PostgresMvFixture:
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:test"] = cs }).Build();
                services.AddSekibanDcbUnsafeWindowMv<T, TRow>(config, "test", Idle);
                break;
            case SqlServerMvFixture: services.AddSekibanDcbUnsafeWindowMvSqlServer<T, TRow>(cs, Idle); break;
            case MySqlMvFixture: services.AddSekibanDcbUnsafeWindowMvMySql<T, TRow>(cs, Idle); break;
            default: services.AddSekibanDcbUnsafeWindowMvSqlite<T, TRow>(cs, Idle); break;
        }
    }

    [SkippableTheory]
    [InlineData("first")]
    [InlineData("last")]
    [InlineData("other")]
    [InlineData("alone")]
    public void MissingRegistryFailsForTheCorrectView(string order)
    {
        var services = Services(false);
        if (order == "other") Add<Other, object>(services);
        if (order == "last") Add<Ordinary, Row>(services);
        Add<Personal, Row>(services);
        if (order == "first") Add<Ordinary, Row>(services);
        using var sp = services.BuildServiceProvider();
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetServices<IHostedService>());
        Assert.Contains("PersonalWindow", ex.Message);
        Assert.Contains(nameof(IExternalValueProviderRegistry), ex.Message);
    }

    [SkippableFact]
    public void DuplicateKeepsFirstConnectionAndUnkeyedAliases()
    {
        var services = Services(true);
        Add<Personal, Row>(services);
        Add<Personal, Row>(services, "ignored");
        using var sp = services.BuildServiceProvider();
        Assert.Single(sp.GetServices<IHostedService>());
        Assert.Contains(_logs, l => l.Level == LogLevel.Warning && l.Text.Contains("Duplicate"));
        Assert.Same(sp.GetRequiredService<Personal>(), sp.GetRequiredService<IUnsafeWindowMvProjector<Row>>());
        var keyed = services.Where(d => d.IsKeyedService).ToList();
        Assert.Equal(Connection, sp.GetRequiredKeyedService<string>(keyed.Single(d => d.ServiceType == typeof(string)).ServiceKey));
        var aliases = keyed.Where(d => d.ServiceType.Name.Contains("Initializer") ||
            d.ServiceType.Name.Contains("CatchUpWorker") || d.ServiceType.Name.Contains("Promoter")).ToList();
        Assert.Equal(3, aliases.Count);
        foreach (var d in aliases)
            Assert.Same(sp.GetRequiredKeyedService(d.ServiceType, d.ServiceKey), sp.GetRequiredService(d.ServiceType));
    }

    private static async Task Until(Func<Task<bool>> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!await done()) await Task.Delay(20, timeout.Token);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedRowLoopsAreIndependent(bool personalFirst)
    {
        await using var ordinary = Create(new Ordinary());
        await ordinary.ResetTablesAsync();
        var services = Services(true);
        if (personalFirst) Add<Personal, Row>(services);
        Add<Ordinary, Row>(services);
        if (!personalFirst) Add<Personal, Row>(services);
        using var sp = services.BuildServiceProvider();
        var loops = sp.GetServices<IHostedService>().ToArray();
        Assert.Equal(2, loops.Length);
        await Append(At(1));
        _vault.FailAt = 1;
        var personal = loops[personalFirst ? 0 : 1];
        var plain = loops[personalFirst ? 1 : 0];
        try
        {
            await personal.StartAsync(default);
            await Until(() => Task.FromResult(_logs.Any(l => l.Level == LogLevel.Warning)));
            _vault.FailAt = int.MaxValue;
            await plain.StartAsync(default);
            await Until(async () => await Count(ordinary.SafeTable) == 1);
            Assert.Single(_vault.Reads);
            Assert.Equal("ordinary", await Location(ordinary.SafeTable));
            await Until(async () => await Count(Safe) == 1);
            Assert.Equal("personal-private-1", await Location(Safe));
        }
        finally
        {
            foreach (var loop in loops) await loop.StopAsync(default);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromotionFailureAfterCommittedStreamWaits(bool unregistered)
    {
        var services = Services(true);
        Add<Personal, Row>(services);
        using var sp = services.BuildServiceProvider();
        var loop = Assert.Single(sp.GetServices<IHostedService>());
        _vault.Unregister = unregistered;
        _vault.FailAt = 2;
        var ev = At(1);
        await Append(ev);
        try
        {
            await loop.StartAsync(default);
            await Until(() => Task.FromResult(_vault.Resolutions.Count >= 3));
            var times = _vault.Resolutions.ToArray();
            var elapsed = Stopwatch.GetElapsedTime(times[1], times[2]);
            Assert.True(elapsed >= (unregistered ? Idle : TimeSpan.FromSeconds(1)) - TimeSpan.FromMilliseconds(15));
            Assert.Equal(ev.SortableUniqueIdValue, await Resume());
            Assert.Equal(1, await Count(Pending));
            Assert.Equal(0, await Count(Safe));
            if (unregistered)
                Assert.Contains(_logs, l => l.Level == LogLevel.Error && l.Error is MvProviderNotRegisteredException);
            else
            {
                Assert.Contains(_logs, l => l.Level == LogLevel.Warning && l.Error is null &&
                    l.Text == "External value provider 'vault' is unavailable.");
                Assert.DoesNotContain(_logs, l => l.Level == LogLevel.Error || l.Text.Contains("private"));
            }
        }
        finally { await loop.StopAsync(default); }
    }
}
