using static Sekiban.Dcb.MaterializedView.MultiProvider.Tests.UnsafeWindowMvEraseTestTables;
using System.Data;
using System.Data.Common;
using Dapper;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dcb.Domain.WithoutResult.Weather;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
using Xunit;

namespace Sekiban.Dcb.MaterializedView.MultiProvider.Tests;

internal interface IWeatherWindowHarness : IUnsafeWindowTestHarness
{
    Task ApplyInTransactionAsync(DbConnection connection, DbTransaction transaction, Event ev, CancellationToken ct);
}

[Collection(nameof(PostgresMvCollection))]
public sealed class PostgresEraseTests(PostgresMvFixture fixture) : WindowEraseTests(fixture);

[Collection(nameof(MySqlMvCollection))]
public sealed class MySqlEraseTests(MySqlMvFixture fixture) : WindowEraseTests(fixture)
{
    [SkippableFact]
    public Task TombstoneInheritsKeyAfterDatabaseCollationChange() => CheckCollation(true);

    [SkippableFact]
    public Task CompatibleGapReadersRetryAfterDeadlock() => RaceGapInserts();

    [SkippableFact]
    public Task PromotionReadsCurrentCeilingAfterKeyLock() => CheckCurrentCeiling();
}

[Collection(nameof(SqlServerMvCollection))]
public sealed class SqlServerEraseTests(SqlServerMvFixture fixture) : WindowEraseTests(fixture)
{
    [SkippableFact]
    public Task TombstoneInheritsExplicitLiveKeyCollation() => CheckCollation(false);

    [SkippableFact]
    public async Task FailedTimeoutRestoreKeepsOriginalLockError()
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(fixture.ConnectionStringForTests);
        await connection.OpenAsync();
        DbTransaction? intervening = null;
        // Simulate a connection that remains open but cannot execute the
        // restore command after the original (missing table) error.
        var tables = PrefixTables("missing_" + Guid.NewGuid().ToString("N"), WindowDialect.SqlServer, _ =>
        {
            intervening = connection.BeginTransaction();
            return WindowFailure.Fatal;
        });
        try
        {
            var session = new WindowSession(tables, connection, null, default);
            var error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => session.LockAsync("key", true));
            Assert.Equal(208, error.Number);
            Assert.IsType<InvalidOperationException>(error.Data["LockTimeoutRestoreError"]);
        }
        finally
        {
            if (intervening is not null) await intervening.DisposeAsync();
        }
    }
}

[Collection(nameof(SqliteMvCollection))]
public sealed class SqliteEraseTests(SqliteMvFixture fixture) : WindowEraseTests(fixture);

public abstract class WindowEraseTests(MultiProviderFixtureBase fixture) : IAsyncLifetime
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Projection _projector = new();
    private IWeatherWindowHarness _view = null!;
    private DbConnection _db = null!;
    private string Safe => _view.SafeTable;
    private string Pending => _view.UnsafeTable;
    private string Tomb => Safe[..^5] + "_tombstone";
    private string Checkpoint => Safe[..^5] + "_checkpoint";

    private IWeatherWindowHarness Create(int limit = 256, IEventStore? store = null)
    {
        var cs = fixture.ConnectionStringForTests;
        return fixture switch
        {
            PostgresMvFixture => new PostgresUnsafeWindowHarness(
                new Npgsql.NpgsqlConnectionStringBuilder(cs) { Options = "-c default_transaction_isolation=repeatable\\ read" }.ConnectionString,
                fixture, _projector, limit, store),
            SqlServerMvFixture => new SqlServerUnsafeWindowHarness(cs, fixture, _projector, limit, store),
            MySqlMvFixture => new MySqlUnsafeWindowHarness(cs, fixture, _projector, limit, store),
            _ => new SqliteUnsafeWindowHarness(cs, fixture, _projector, limit, store)
        };
    }

    public async Task InitializeAsync()
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage ?? "Database unavailable");
        fixture.EventStore.Clear();
        _view = Create();
        await _view.ResetTablesAsync();
        _db = await _view.OpenConnectionAsync();
    }

    public async Task DisposeAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
        if (_view is not null) await _view.DisposeAsync();
    }

    private sealed class Projection : IUnsafeWindowMvProjector<WeatherForecastUnsafeRow>
    {
        private readonly WeatherForecastUnsafeWindowMvV1 _weather = new();
        public ITag Shared { get; } = new WeatherForecastTag(Guid.NewGuid());
        public string ViewName => "EraseRegressionWithAnIntentionallyLongNameThatRequiresHashTruncation";
        public int ViewVersion => 1;
        // The host computes due times and the container checks them. Allow for
        // clock skew. Tests for future rows set the exact due time explicitly.
        public TimeSpan SafeWindow => TimeSpan.FromMinutes(-1);
        public UnsafeWindowMvSchema Schema => _weather.Schema;
        public bool EmptyReplay { get; set; }
        public bool WrongKey { get; set; }
        public Action<Event>? OnApply { get; set; }
        public IReadOnlyList<ITag> TagsForProjectionKey(string key) => EmptyReplay ? [] : [Shared];

        public string? GetProjectionKey(Event ev) => ev.Payload switch
        {
            WeatherForecastCreated { Location: "irrelevant" } => null,
            WeatherForecastCreated { Location: "erase", Summary: { } raw } => raw.ToLowerInvariant(),
            _ => _weather.GetProjectionKey(ev)
        };

        public UnsafeWindowMvApplyOutcome Apply(WeatherForecastUnsafeRow? current, Event ev)
        {
            OnApply?.Invoke(ev);
            var key = GetProjectionKey(ev)!;
            return ev.Payload switch
            {
                WeatherForecastCreated { Location: "erase" } => new UnsafeWindowMvApplyOutcome.Erase(WrongKey ? "wrong" : key),
                WeatherForecastCreated { Location: "noop" } => new UnsafeWindowMvApplyOutcome.NoChange(),
                WeatherForecastCreated { Location: "delete" } => new UnsafeWindowMvApplyOutcome.Delete(key),
                WeatherForecastCreated { Location: "fresh" } when current is not null =>
                    throw new InvalidOperationException("Recreated row inherited state"),
                _ => _weather.Apply(current, ev)
            };
        }
    }

    private Event Fact(Guid key, string operation)
    {
        var id = Guid.NewGuid();
        return new Event(new WeatherForecastCreated(key, operation, new DateOnly(2026, 1, 1), 1,
                operation == "erase" ? key.ToString().ToUpperInvariant() : null),
            SortableUniqueId.GenerateNew(), nameof(WeatherForecastCreated), id,
            new EventMetadata(id.ToString(), id.ToString(), "test"), [_projector.Shared.GetTag()]);
    }

    private Task Append(params Event[] events) => fixture.EventStore.WriteEventsAsync(events);
    private Task<int> CatchUp() => _view.CatchUpOnceAsync(default);
    private Task<int> Promote() => _view.PromoteOnceAsync(default);
    private Task Inject(Event ev) => _view.ApplyEventDirectlyAsync(ev, default);
    private Task<string> Resume() => _db.QuerySingleAsync<string>($"SELECT _last_sortable_unique_id FROM {Checkpoint}");
    private Task<int> Count(string table) => _db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {table} WHERE _projection_key=@k", new { k = _a.ToString() });
    private Task<long> Version(string table) => _db.QuerySingleAsync<long>($"SELECT _last_event_version FROM {table} WHERE _projection_key=@k", new { k = _a.ToString() });
    private Task<bool> Rebuild() => _db.QuerySingleAsync<bool>($"SELECT _needs_rebuild FROM {Pending} WHERE _projection_key=@k", new { k = _a.ToString() });

    protected async Task CheckCollation(bool mysql)
    {
        var tables = PrefixTables("legacy_" + Guid.NewGuid().ToString("N"),
            mysql ? WindowDialect.MySql : WindowDialect.SqlServer, _ => WindowFailure.Fatal);
        var original = mysql ? await _db.QuerySingleAsync<string>("SELECT @@collation_database") : null;
        var type = mysql ? "VARCHAR" : "NVARCHAR";
        var collation = mysql ? "" : "COLLATE Latin1_General_100_BIN2";
        Task<string> KeyCollation(string table) => _db.QuerySingleAsync<string>($"""
            SELECT COLLATION_NAME FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = @table AND COLUMN_NAME = '_projection_key'
            AND TABLE_SCHEMA = {(mysql ? "DATABASE()" : "SCHEMA_NAME()")}
            """, new { table });
        try
        {
            foreach (var table in new[] { tables.Safe, tables.Pending })
                await _db.ExecuteAsync($"""
                    CREATE TABLE {table} (_projection_key {type}(160) {collation} NOT NULL PRIMARY KEY,
                        _last_sortable_unique_id {type}(64) {collation} NOT NULL)
                    """);
            var expected = await KeyCollation(tables.Safe);
            if (mysql)
                await _db.ExecuteAsync($"ALTER DATABASE COLLATE {(expected == "utf8mb4_bin" ? "utf8mb4_general_ci" : "utf8mb4_bin")}");
            await tables.InitializeAsync(_db, [], default);
            Assert.Equal(expected, await KeyCollation(tables.Tombstone));
            await _db.ExecuteAsync($"DROP TABLE {tables.Tombstone}");
            await _db.ExecuteAsync($"CREATE TABLE {tables.Tombstone} (_projection_key {type}(160) NOT NULL PRIMARY KEY)");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tables.InitializeAsync(_db, [], default));
            Assert.Contains("collation", error.Message);
        }
        finally
        {
            if (mysql) await _db.ExecuteAsync($"ALTER DATABASE COLLATE {original}");
            foreach (var table in new[] { tables.Tombstone, tables.Checkpoint, tables.Pending, tables.Safe })
                await _db.ExecuteAsync($"DROP TABLE IF EXISTS {table}");
        }
    }

    protected async Task CheckCurrentCeiling()
    {
        var first = Fact(_a, "first");
        await Append(first);
        await CatchUp();
        await using var tx = await _db.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var tables = PrefixTables(Safe[..^5], WindowDialect.MySql, _ => WindowFailure.Fatal);
        var session = new WindowSession(tables, _db, tx, default);
        Assert.Single(await session.CandidatesAsync(1));
        var next = Fact(_a, "new");
        await Append(next);
        await CatchUp();
        Assert.NotNull(await session.LockAsync(_a.ToString(), true));
        Assert.Equal(first.SortableUniqueIdValue, await session.ScalarAsync(tables.Resume));
        Assert.Equal(next.SortableUniqueIdValue, await session.ScalarAsync(tables.PromotionCeiling));
    }

    [SkippableFact]
    public async Task MissingCheckpointResumesAtLegacyMaximumAndAdvances()
    {
        var first = Fact(_a, "safe");
        await Append(first);
        await CatchUp();
        await Promote();
        var pending = Fact(_b, "pending");
        await Append(pending);
        await CatchUp();
        await _db.ExecuteAsync($"DELETE FROM {Checkpoint}");
        Assert.Equal(0, await CatchUp());
        Assert.Equal(pending.SortableUniqueIdValue, await Resume());
        var next = Fact(_a, "next");
        await Append(next);
        Assert.Equal(1, await CatchUp());
        Assert.Equal(next.SortableUniqueIdValue, await Resume());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyRowAtEraseBoundaryCannotSeedRecreation(bool promoteFirst)
    {
        var stale = Fact(_a, "old");
        await Append(stale);
        await CatchUp();
        if (promoteFirst) await Promote();
        await _db.ExecuteAsync($"""
            INSERT INTO {Tomb} (_projection_key, _last_sortable_unique_id, _last_event_version, _erased_at)
            VALUES (@key, @position, 1, CURRENT_TIMESTAMP)
            """, new { key = _a.ToString(), position = stale.SortableUniqueIdValue });
        await Append(Fact(_a, "fresh"));
        Assert.Equal(1, await CatchUp());
        Assert.Equal(1, await Version(Pending));
        Assert.Equal(1, await Promote());
        Assert.Equal(1, await Version(Safe));
    }

    [SkippableTheory]
    [InlineData("erase", "new")]
    [InlineData("erase", "delete")]
    [InlineData("delete", "new")]
    [InlineData("late", "delete")]
    public async Task NewerWritesPreserveOutstandingRebuild(string operation, string tail)
    {
        var first = Fact(_a, "first");
        var late = Fact(_a, operation);
        var safe = Fact(_a, "safe");
        var newer = Fact(_a, tail);
        await Append(first, safe);
        await CatchUp();
        await Promote();
        await Append(late, newer);
        await Inject(late);
        Assert.True(await Rebuild());
        Assert.Equal(1, await CatchUp());
        Assert.True(await Rebuild());
        Assert.Equal(1, await Promote());
        Assert.Equal(operation == "erase" ? 2 : 4, await Version(Safe));
        Assert.Equal(tail == "delete", await _db.QuerySingleAsync<bool>($"SELECT _is_deleted FROM {Safe}"));
        Assert.Equal(tail == "delete" ? "safe" : tail, await _db.QuerySingleAsync<string>($"SELECT location FROM {Safe}"));
        if (operation == "erase")
            Assert.Equal(late.SortableUniqueIdValue, await _db.QuerySingleAsync<string>($"SELECT _last_sortable_unique_id FROM {Tomb}"));
    }

    private async Task AssertGone(Event boundary, long version)
    {
        foreach (var table in new[] { Safe, Pending, Safe[..^5] + "_current", _view.CurrentLiveView })
            Assert.Equal(0, await Count(table));
        var row = (IDictionary<string, object>)await _db.QuerySingleAsync($"SELECT * FROM {Tomb} WHERE _projection_key=@k", new { k = _a.ToString() });
        Assert.Equal(new[] { "_projection_key", "_last_sortable_unique_id", "_last_event_version", "_erased_at" }, row.Keys);
        Assert.Equal(boundary.SortableUniqueIdValue, row["_last_sortable_unique_id"]);
        Assert.NotNull(row["_erased_at"]);
        Assert.Equal(version, Convert.ToInt64(row["_last_event_version"]));
    }

    [SkippableFact]
    public async Task CanonicalEraseBeforeFirstPromotionLeavesNoBusinessRow()
    {
        var original = Fact(_a, "first");
        var erase = Fact(_a, "erase");
        await Append(original);
        await CatchUp();
        if (fixture is SqlServerMvFixture)
        {
            // The fixture collation accepts the uppercase alias from the erase payload.
            Assert.Equal(1, await _db.QuerySingleAsync<int>(
                $"SELECT COUNT(*) FROM {Pending} WHERE _projection_key=@alias",
                new { alias = _a.ToString().ToUpperInvariant() }));
        }
        await Append(erase);
        await CatchUp();
        await AssertGone(erase, 1);
        Assert.Equal(0, await Promote());
        await Inject(original);
        await AssertGone(erase, 1);
    }

    [SkippableFact]
    public async Task PhysicalRemovalAndFinalBoundarySurviveRestartAndRecreation()
    {
        Assert.Equal(60, Tomb.Length);
        var original = Fact(_a, "old");
        await Append(original);
        await CatchUp();
        Assert.Equal(1, await Promote());
        await Append(Fact(_a, "delete"));
        await CatchUp();
        Assert.Equal(1, await Count(Pending));
        var erase = Fact(_a, "erase");
        await Append(erase);
        await CatchUp();
        await AssertGone(erase, 1);
        await using var restart = Create();
        await restart.InitializeAsync(default);
        Assert.Equal(0, await restart.CatchUpOnceAsync(default));
        await Inject(original);
        await Inject(erase);
        await AssertGone(erase, 1);
        var second = Fact(_a, "erase");
        await Append(second, Fact(_a, "delete"));
        await CatchUp();
        await AssertGone(second, 2);
        var fresh = Fact(_a, "fresh");
        await Append(fresh);
        await CatchUp();
        await Inject(original);
        Assert.False(await Rebuild());
        Assert.Equal(1, await Version(Pending));
        await Promote();
        await Inject(second);
        Assert.Equal(0, await Count(Pending));
        Assert.Equal(2, await Version(Safe)); // replay includes the no-row Delete
        await Inject(fresh);
        Assert.True(await Rebuild());
        await Promote();
        Assert.Equal(2, await Version(Safe));
        Assert.Equal(2, await Version(Tomb));
    }

    [SkippableFact]
    public async Task PromotionCannotSkipUnreadKeysOrFoldAnUnreadErase()
    {
        var first = Fact(_a, "first");
        await Append(first);
        await CatchUp();
        var other = Fact(_b, "other");
        var erase = Fact(_a, "erase");
        await Append(other, erase);
        Assert.Equal(1, await Promote());
        Assert.Equal(first.SortableUniqueIdValue, await Resume());
        Assert.Equal(1, await Version(Safe));
        Assert.Equal(0, await Count(Tomb));
        Assert.Equal(2, await CatchUp());
        Assert.Equal(1, await Count(Tomb));
        Assert.Equal(0, await Count(Pending));
        Assert.Equal(1, await Promote());
        Assert.Equal("other", await _db.QuerySingleAsync<string>($"SELECT location FROM {Safe}"));
    }

    [SkippableFact]
    public async Task SharedTagReplayCountsOnlyLockedKeyAndRespectsStreamCeiling()
    {
        await Append(Fact(_a, "a"), Fact(_b, "b"), Fact(_a, "noop"));
        await CatchUp();
        Assert.Equal(1, await Version(Pending));
        await Append(Fact(_a, "next"));
        Assert.Equal(2, await Promote());
        Assert.Equal(2, await Version(Safe));
        Assert.Equal("a", await _db.QuerySingleAsync<string>($"SELECT location FROM {Safe} WHERE _projection_key=@k", new { k = _a.ToString() }));
        Assert.Equal(1, await CatchUp());
        Assert.False(await Rebuild());
        Assert.Equal(3, await Version(Pending));
    }

    [SkippableTheory]
    [InlineData("fresh")]
    [InlineData("noop")]
    [InlineData("delete")]
    [InlineData("erase")]
    public async Task LateTagEventsResetFoldAndKeepLatestBoundary(string tail)
    {
        var first = Fact(_a, "first");
        var middle = Fact(_a, "erase");
        var last = Fact(_a, tail);
        var marker = Fact(_a, "irrelevant");
        await Append(first, marker);
        await CatchUp();
        Assert.Equal(marker.SortableUniqueIdValue, await Resume());
        await Append(middle, last);
        Assert.Equal(1, await Promote());
        Assert.Equal(marker.SortableUniqueIdValue, await Resume());
        if (tail == "fresh")
        {
            Assert.Equal(1, await Version(Safe));
            Assert.Equal(1, await Version(Tomb));
            Assert.Equal("fresh", await _db.QuerySingleAsync<string>($"SELECT location FROM {Safe}"));
        }
        else if (tail == "erase") await AssertGone(last, 2);
        else await AssertGone(middle, 1);
    }

    [SkippableFact]
    public async Task WrongEraseKeyRollsBackStreamAndReplay()
    {
        var first = Fact(_a, "first");
        var erase = Fact(_a, "erase");
        await Append(first, erase);
        _projector.WrongKey = true;
        await Assert.ThrowsAsync<InvalidOperationException>(CatchUp);
        Assert.Equal("", await Resume());
        Assert.Equal(0, await Count(Pending));
        fixture.EventStore.Clear();
        await Append(first, Fact(_a, "noop"));
        await CatchUp();
        await Append(erase);
        await Assert.ThrowsAsync<InvalidOperationException>(Promote);
        Assert.Equal(1, await Count(Pending));
        Assert.Equal(0, await Count(Tomb));
    }

    [SkippableFact]
    public async Task EmptyReplayAndReinitializationPreserveNoChangeProgress()
    {
        var noop = Fact(_a, "noop");
        await Append(noop);
        await CatchUp();
        Assert.Equal(noop.SortableUniqueIdValue, await Resume());
        var row = Fact(_a, "pending");
        await Append(row);
        await CatchUp();
        _projector.EmptyReplay = true;
        Assert.Equal(1, await Promote());
        Assert.Equal(0, await Count(Pending));
        await using var restart = Create();
        await restart.InitializeAsync(default);
        Assert.Equal(0, await restart.CatchUpOnceAsync(default));
        Assert.Equal(row.SortableUniqueIdValue, await Resume());
    }

    [SkippableFact]
    public async Task AheadCandidateDoesNotStarveDueRowsAndRebuildWaitsForDueTime()
    {
        var earlier = Fact(_b, "eligible");
        var ahead = Fact(_a, "ahead");
        await Inject(ahead);
        await Append(earlier);
        await CatchUp();
        // Make the ahead row first even with SQLite's whole-second timestamps.
        await _db.ExecuteAsync($"UPDATE {Pending} SET _safe_due_at='2000-01-01 00:00:00' WHERE _projection_key=@k",
            new { k = _a.ToString() });
        await using var small = Create(1);
        Assert.Equal(1, await small.PromoteOnceAsync(default));
        Assert.Equal(1, await Count(Pending));
        Assert.Equal(0, await Promote());
        await Append(ahead);
        await CatchUp();
        Assert.True(await Rebuild());
        await _db.ExecuteAsync($"UPDATE {Pending} SET _safe_due_at='2099-01-01 00:00:00'");
        Assert.Equal(0, await Promote());
        await _db.ExecuteAsync($"UPDATE {Pending} SET _safe_due_at='2001-01-01 00:00:00'");
        Assert.Equal(1, await Promote());
    }

    [SkippableFact]
    public async Task ConcurrentUpgradeSeedsLegacyMaximumExactlyOnce()
    {
        var first = Fact(_a, "safe");
        await Append(first);
        await CatchUp();
        await Promote();
        var second = Fact(_b, "pending");
        await Inject(second);
        await _db.ExecuteAsync($"DROP TABLE {Checkpoint}");
        await using var peer = Create();
        await Task.WhenAll(Task.Run(() => peer.InitializeAsync(default)), Task.Run(() => _view.InitializeAsync(default)));
        Assert.Equal(second.SortableUniqueIdValue, await Resume());
        await _db.ExecuteAsync($"DELETE FROM {Pending}");
        await peer.InitializeAsync(default);
        Assert.Equal(second.SortableUniqueIdValue, await Resume());
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // Return a frozen stream batch so another runner can commit between the
    // store read and the transaction, including on single-writer SQLite.
    private sealed class PausedStore(MultiProviderFixtureBase source)
        : Testing.InMemoryEventStore(source.DomainTypes.EventTypes), IEventStore
    {
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<IEnumerable<SerializableEvent>> IEventStore.ReadAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount)
        {
            var batch = (await source.EventStore.ReadAllSerializableEventsAsync(since, maxCount)).ToArray();
            Read.TrySetResult();
            await Release.Task.WaitAsync(Timeout);
            return batch;
        }
    }

    private sealed class CountingStore(MultiProviderFixtureBase source)
        : Testing.InMemoryEventStore(source.DomainTypes.EventTypes), IEventStore
    {
        public List<(int? MaxCount, int Returned)> Reads { get; } = [];

        Task<IEnumerable<SerializableEvent>> IEventStore.ReadAllSerializableEventsAsync(SortableUniqueId? since) =>
            ReadAsync(since, null);

        Task<IEnumerable<SerializableEvent>> IEventStore.ReadAllSerializableEventsAsync(
            SortableUniqueId? since, int? maxCount) => ReadAsync(since, maxCount);

        private async Task<IEnumerable<SerializableEvent>> ReadAsync(SortableUniqueId? since, int? maxCount)
        {
            var batch = (await source.EventStore.ReadAllSerializableEventsAsync(since, maxCount)).ToArray();
            Reads.Add((maxCount, batch.Length));
            return batch;
        }
    }

    [SkippableFact]
    public async Task CatchUpReadsOnlyOneBatchFromTheStore()
    {
        var store = new CountingStore(fixture);
        await using var view = Create(limit: 2, store: store);
        var facts = Enumerable.Range(1, 5).Select(i => Fact(i % 2 == 0 ? _a : _b, $"fact {i}")).ToArray();
        foreach (var fact in facts) await Append(fact);

        foreach (var (applied, last) in new[] { (2, 1), (2, 3), (1, 4) })
        {
            Assert.Equal(applied, await view.CatchUpOnceAsync(default));
            Assert.Equal(facts[last].SortableUniqueIdValue, await Resume());
        }

        Assert.Equal(0, await view.CatchUpOnceAsync(default));
        Assert.Equal([(2, 2), (2, 2), (2, 1), (2, 0)], store.Reads);
    }

    [SkippableFact]
    public async Task TwoStreamBatchesCommitInReverseWithoutRegressingCheckpoint()
    {
        var pause = new PausedStore(fixture);
        await using var slower = Create(store: pause);
        await Append(Fact(_a, "irrelevant"));
        var old = slower.CatchUpOnceAsync(default);
        await pause.Read.Task.WaitAsync(Timeout);
        var newest = Fact(_b, "new");
        await Append(newest);
        Assert.Equal(2, await CatchUp());
        pause.Release.SetResult();
        Assert.Equal(1, await old);
        Assert.Equal(newest.SortableUniqueIdValue, await Resume());
    }

    private Task<DbTransaction> Begin() => _db.BeginTransactionAsync(fixture switch
    {
        PostgresMvFixture => IsolationLevel.ReadCommitted,
        MySqlMvFixture => IsolationLevel.RepeatableRead,
        _ => IsolationLevel.Unspecified
    }).AsTask();

    [SkippableFact]
    public async Task OlderStreamWaitsForAbsentKeyEraseAndReadsCommittedBoundary()
    {
        if (fixture is PostgresMvFixture)
            Assert.Equal("repeatable read", await _db.QuerySingleAsync<string>("SHOW default_transaction_isolation"));
        var older = Fact(_a, "older");
        var erase = Fact(_a, "erase");
        await Append(older);
        await using var tx = await Begin();
        await _view.ApplyInTransactionAsync(_db, tx, erase, default);
        var runner = Task.Run(CatchUp);
        await Task.Delay(200);
        Assert.False(runner.IsCompleted);
        await tx.CommitAsync();
        Assert.Equal(1, await runner.WaitAsync(Timeout));
        await AssertGone(erase, 1);
    }

    [SkippableFact]
    public async Task PromotionSkipsBusyKeyOrWaitsForSqliteWriter()
    {
        var first = Fact(_a, "row");
        await Append(first);
        await CatchUp();
        await using var tx = await Begin();
        await _view.ApplyInTransactionAsync(_db, tx, Fact(_a, "noop"), default);
        var round = Task.Run(Promote);
        if (fixture is SqliteMvFixture)
        {
            await Task.Delay(150);
            Assert.False(round.IsCompleted);
        }
        else
        {
            Assert.Equal(0, await round.WaitAsync(Timeout));
        }
        await tx.CommitAsync();
        Assert.Equal(1, await round.WaitAsync(Timeout) + await Promote());
        Assert.Equal(1, await Count(Safe));
    }

    [SkippableFact]
    public async Task PromotionCommitsBoundaryWhileOlderStreamIsInFlight()
    {
        var pause = new PausedStore(fixture);
        await using var slow = Create(store: pause);
        var first = Fact(_a, "first");
        var erase = Fact(_a, "erase");
        await Append(first);
        var old = slow.CatchUpOnceAsync(default);
        await pause.Read.Task.WaitAsync(Timeout);
        await Append(Fact(_a, "noop"));
        await CatchUp();
        await Append(erase);
        Assert.Equal(1, await Promote());
        pause.Release.SetResult();
        Assert.Equal(1, await old);
        await AssertGone(erase, 1);
    }

    protected async Task RaceGapInserts()
    {
        // Both locking reads see a gap. Neither transaction may insert until
        // the other has acquired its compatible gap locks too.
        var other = new Testing.InMemoryEventStore(fixture.DomainTypes.EventTypes);
        await using var later = Create(store: other);
        var older = Fact(_a, "older");
        var erase = Fact(_a, "erase");
        await Append(older);
        await other.WriteEventsAsync([erase]);
        using var rendezvous = new Barrier(2);
        var calls = 0;
        _projector.OnApply = _ =>
        {
            if (Interlocked.Increment(ref calls) <= 2 && !rendezvous.SignalAndWait(Timeout))
                throw new TimeoutException("Both readers must reach the gap");
        };
        var results = await Task.WhenAll(Task.Run(CatchUp), Task.Run(() => later.CatchUpOnceAsync(default)));
        Assert.Equal(new[] { 1, 1 }, results);
        await AssertGone(erase, 1);
        Assert.Equal(erase.SortableUniqueIdValue, await Resume());
    }
}

internal static class UnsafeWindowMvEraseTestTables
{
    internal static WindowTables PrefixTables(
        string prefix, WindowDialect dialect, Func<System.Data.Common.DbException, WindowFailure> classify) =>
        new(prefix + "_safe", prefix + "_unsafe", prefix + "_tombstone", prefix + "_checkpoint", dialect, classify);
}
