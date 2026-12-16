using System.Data;
using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;
using Sekiban.Dcb.MaterializedView.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Orleans.TestingHost;
using Sekiban.Dcb.MaterializedView.MySql;
using Sekiban.Dcb.MaterializedView.Orleans;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Testing;
using Xunit;
using LockKind = Sekiban.Dcb.MaterializedView.MvLifecycleTestHooks.LockKind;
using Transactions = System.Transactions;

namespace Sekiban.Dcb.MaterializedView.MultiProvider.Tests;

[Collection(nameof(PostgresMvCollection))]
public sealed class PostgresMvRetirementTests(PostgresMvFixture fixture) : MvRetirementTests(fixture);

[Collection(nameof(MySqlMvCollection))]
public sealed class MySqlMvRetirementTests(MySqlMvFixture fixture) : MvRetirementTests(fixture)
{
    [SkippableFact]
    public async Task NonStrictRegistrationCannotTruncateIntoRetiredVersion()
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage);
        await fixture.ResetAsync();
        var cs = new MySqlConnectionStringBuilder(fixture.ConnectionStringForTests)
        {
            Pooling = true, MaximumPoolSize = 1, ConnectionReset = false, ApplicationName = "retirement-length"
        }.ConnectionString;
        await using var session = new MySqlConnection(cs);
        await session.OpenAsync();
        await session.ExecuteAsync("SET SESSION sql_mode = ''");
        await session.CloseAsync();
        var store = new MySqlMvRegistryStore(cs);
        var view = new string('v', 200);
        var (entry, coordinator) = await PrepareRetirementAsync(store, fixture.Executor, view);
        Assert.Equal(MvRetirementOutcome.Retired, (await coordinator.RetireAsync(view, 1, 2)).Outcome);

        var extra = entry with { LogicalTable = "extra", PhysicalTable = "extra_table" };
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(extra with { ViewName = view + "x" }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(extra with { ServiceId = view + "x" }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(extra with { LogicalTable = view + "x" }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(extra with { PhysicalTable = new string('p', 257) }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetActiveAsync(entry.ServiceId, view + "x", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.RetireAsync(view + "x", 1, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.RetireAsync("short ", 1, 2));
        Assert.Equal(MvStatus.Retired, Assert.Single(await store.GetEntriesAsync(entry.ServiceId, view, 1)).Status);
        await session.OpenAsync();
        Assert.Equal("", await session.ExecuteScalarAsync<string>("SELECT @@SESSION.sql_mode"));
        await MySqlConnection.ClearPoolAsync(session);
    }

    [SkippableFact]
    public async Task QueryNeverIssuesRolledBackSwitch()
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage);
        await fixture.ResetAsync();
        const string service = MultiProviderFixtureBase.ServiceId;
        var projector = new CrossProviderWeatherForecastMvV1();
        var view = projector.ViewName;
        var registry = fixture.Services.GetRequiredService<IMvRegistryStore>();
        await registry.EnsureInfrastructureAsync();
        foreach (var version in new[] { 1, 2 })
            await registry.RegisterAsync(new MvRegistryEntry
            {
                ServiceId = service, ViewName = view, ViewVersion = version, LogicalTable = "main",
                PhysicalTable = $"table{version}", Status = MvStatus.Ready, LastUpdated = DateTimeOffset.UtcNow
            });
        await registry.SetActiveAsync(service, view, 1);

        var dirty = await DirtyReaderAsync(fixture.ConnectionStringForTests);
        await using var writer = await fixture.OpenConnectionAsync();
        await using var tx = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("""
            UPDATE sekiban_mv_active SET active_version = 2, active_generation = active_generation + 1
            WHERE service_id = @service AND view_name = @view
            """, new { service, view }, tx);
        Assert.Equal(2, (await dirty.GetActiveAsync(service, view))!.ActiveVersion);
        var client = DispatchProxy.Create<IClusterClient, QueryProxy>();
        var grain = DispatchProxy.Create<IMaterializedViewGrain, QueryProxy>();
        ((QueryProxy)(object)client).GetGrain = key =>
        {
            Assert.Equal(MvGrainKey.Build(service, view, 1), key);
            return grain;
        };
        ((QueryProxy)(object)grain).Start = () => Task.CompletedTask;
        var accessor = new MvOrleansQueryAccessor(client, dirty, new DefaultServiceIdProvider(),
            fixture.Services.GetRequiredService<IMvStorageInfoProvider>());
        var context = await accessor.GetAsync(projector, service);
        await tx.RollbackAsync();
        Assert.Equal(1, context.ViewVersion);
        Assert.Equal(await registry.GetActiveAsync(service, view), context.ActivePointer);
    }

    internal static async Task<MySqlMvRegistryStore> DirtyReaderAsync(string connectionString)
    {
        // Reuse exactly one reader session without resetting its isolation on checkout.
        var cs = new MySqlConnectionStringBuilder(connectionString)
        {
            Pooling = true, MaximumPoolSize = 1, ConnectionReset = false
        }.ConnectionString;
        await using (var reader = new MySqlConnection(cs))
        {
            await reader.OpenAsync();
            await reader.ExecuteAsync("SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED");
        }
        return new MySqlMvRegistryStore(cs);
    }
}

[Collection(nameof(SqlServerMvCollection))]
public sealed class SqlServerMvRetirementTests(SqlServerMvFixture fixture) : MvRetirementTests(fixture);

[Collection(nameof(SqliteMvCollection))]
public sealed class SqliteMvRetirementTests(SqliteMvFixture fixture) : MvRetirementTests(fixture)
{
    [Fact]
    public async Task BusyCommitAbortsAndRollsBack()
    {
        var cs = $"Data Source={Path.GetTempFileName()};Pooling=False;Default Timeout=1";
        try
        {
            var store = new SqliteMvRegistryStore(cs);
            var executor = new SqliteMvExecutor(fixture.EventStoreFactory, store, Options.Create(new MvOptions()),
                NullLogger<SqliteMvExecutor>.Instance, cs);
            var (entry, coordinator) = await PrepareRetirementAsync(store, executor, "Busy");
            await using var reader = new SqliteConnection(cs);
            await reader.OpenAsync();
            Assert.Equal("delete", await reader.ExecuteScalarAsync<string>("PRAGMA journal_mode=DELETE"));
            using var tx = reader.BeginTransaction(deferred: true);
            await reader.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sekiban_mv_registry", transaction: tx);
            var attempted = false;
            MvLifecycleTestHooks.RetirementCommit.Value = sent => attempted = !sent;
            var result = await coordinator.RetireAsync(entry.ViewName, 1, 2);
            Assert.True(attempted);
            Assert.Equal(MvRetirementOutcome.Aborted, result.Outcome);
            tx.Rollback();
            Assert.Equal(MvStatus.Ready, Assert.Single(await store.GetEntriesAsync(entry.ServiceId, entry.ViewName, 1)).Status);
        }
        finally
        {
            MvLifecycleTestHooks.RetirementCommit.Value = null;
            File.Delete(new SqliteConnectionStringBuilder(cs).DataSource);
        }
    }
}

public abstract class MvRetirementTests(MultiProviderFixtureBase fixture)
{
    protected static async Task<(MvRegistryEntry, MvGenerationCoordinator)> PrepareRetirementAsync(
        IMvRegistryStore store, IMvExecutor executor, string view)
    {
        const string service = MultiProviderFixtureBase.ServiceId;
        var entry = new MvRegistryEntry
        {
            ServiceId = service, ViewName = view, ViewVersion = 1, LogicalTable = "main",
            PhysicalTable = "removed", Status = MvStatus.Ready, LastUpdated = DateTimeOffset.UtcNow
        };
        await store.EnsureInfrastructureAsync();
        await store.RegisterAsync(entry);
        await store.SetActiveAsync(service, view, 2);
        return (entry, new MvGenerationCoordinator(executor, store,
            Options.Create(new MvOptions { ServiceId = service, EnableVersionRetirement = true })));
    }

    [SkippableFact]
    public async Task CoordinatorGrainRetiresRemovedVersion()
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage);
        await fixture.ResetAsync();
        const string service = MultiProviderFixtureBase.ServiceId;
        const string view = "Removed";
        var registry = fixture.Services.GetRequiredService<IMvRegistryStore>();
        await registry.EnsureInfrastructureAsync();
        await registry.RegisterAsync(new MvRegistryEntry
        {
            ServiceId = service, ViewName = view, ViewVersion = 1, LogicalTable = "main",
            PhysicalTable = "removed", Status = MvStatus.Ready, LastUpdated = DateTimeOffset.UtcNow
        });
        await using (var connection = await fixture.OpenConnectionAsync())
            await connection.ExecuteAsync("""
                UPDATE sekiban_mv_registry SET current_checkpoint_truth = '{}'
                WHERE service_id = @service AND view_name = @view AND view_version = 1
                """, new { service, view });
        await registry.SetActiveAsync(service, view, 2);
        var storage = fixture.Services.GetRequiredService<IMvStorageInfoProvider>();
        var options = Options.Create(new MvOptions { ServiceId = service, EnableVersionRetirement = true });
        OrleansTargetIsolationContext.Current = new(
            new NativeMvApplyHostFactory([], fixture.DomainTypes.EventTypes, storage),
            fixture.Executor, registry, storage, options, new CountingProjectionStatusStore(new TargetProviderIoCounter()));
        var builder = new TestClusterBuilder { PortAllocator = new MaterializedViewTestPorts() };
        builder.Options.InitialSilosCount = 1;
        builder.AddSiloBuilderConfigurator<OrleansTargetIsolationSiloConfigurator>();
        builder.AddClientBuilderConfigurator<OrleansTargetIsolationClientConfigurator>();
        using var cluster = builder.Build();
        try
        {
            await cluster.DeployAsync();
            var coordinator = cluster.Client.GetGrain<IMvVersionRetirementGrain>(
                MvGenerationCoordinatorGrainKey.Build(service, view));
            Assert.Equal(MvRetirementOutcome.Retired, (await coordinator.RetireAsync(1, 2)).Outcome);
            var generations = cluster.Client.GetGrain<IMvGenerationCoordinatorGrain>(
                MvGenerationCoordinatorGrainKey.Build(service, view));
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => generations.PrepareGenerationAsync(1));
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => generations.SwitchAsync(1));
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => generations.ForceReverseAsync(1, 2, 1, "rollback"));
            var grain = cluster.Client.GetGrain<IMaterializedViewGrain>(MvGrainKey.Build(service, view, 1));
            Assert.Equal(MvStatus.Retired, (await grain.GetStatusAsync()).Status);
            await grain.EnsureStartedAsync();
            await grain.RefreshAsync();
            Assert.Equal(MvStatus.Retired, (await grain.GetStatusAsync()).Status);
        }
        finally
        {
            await cluster.StopAllSilosAsync();
            OrleansTargetIsolationContext.Current = null;
        }
    }

    [SkippableFact]
    public Task FenceAndPermanentTombstone() => MvGenerationSwitchAssertions.RetirementAsync(fixture);

    [SkippableTheory]
    [InlineData("switch")]
    [InlineData("pinned")]
    [InlineData("inactive")]
    [InlineData("aba")]
    [InlineData("moving")]
    [InlineData("retired-at-limit")]
    public Task RetirementQueryFinalRead(string scenario) => CheckQueryAsync(scenario, false);

    [SkippableTheory]
    [InlineData("switch")]
    [InlineData("inactive")]
    public Task RetirementQueryIgnoresAmbientRepeatableRead(string scenario) => CheckQueryAsync(scenario, true);

    private async Task CheckQueryAsync(string scenario, bool ambient)
    {
        Skip.IfNot(fixture.IsAvailable, fixture.AvailabilityMessage);
        await fixture.ResetAsync();
        var store = fixture.Services.GetRequiredService<IMvRegistryStore>();
        await store.EnsureInfrastructureAsync();
        var projector = new CrossProviderWeatherForecastMvV1();
        var view = projector.ViewName;
        const string service = MultiProviderFixtureBase.ServiceId;
        foreach (var version in new[] { 1, 2 })
            await store.RegisterAsync(new MvRegistryEntry
            {
                ServiceId = service, ViewName = view, ViewVersion = version, LogicalTable = "main",
                PhysicalTable = $"table{version}", Status = MvStatus.Ready, LastUpdated = DateTimeOffset.UtcNow
            });

        var retirement = new MvGenerationCoordinator(fixture.Executor, store, Options.Create(
            new MvOptions { ServiceId = service, EnableVersionRetirement = true }));
        Task Point(int version) => store.SetActiveAsync(service, view, version);
        await Point(scenario == "inactive" ? 2 : 1);
        var starts = 0;
        var client = DispatchProxy.Create<IClusterClient, QueryProxy>();
        var grain = DispatchProxy.Create<IMaterializedViewGrain, QueryProxy>();
        ((QueryProxy)(object)client).GetGrain = key =>
        {
            Assert.Equal(MvGrainKey.Build(service, view, starts > 0 && scenario == "switch" ? 2 : 1), key);
            return grain;
        };
        ((QueryProxy)(object)grain).Start = async () =>
        {
            starts++;
            if (starts > 1 && scenario is not ("moving" or "retired-at-limit")) return;
            // Simulate a separate host committing outside the query caller's transaction.
            using var host = new Transactions.TransactionScope(
                Transactions.TransactionScopeOption.Suppress, Transactions.TransactionScopeAsyncFlowOption.Enabled);
            if (scenario != "inactive") await Point(2);
            if (scenario is "moving" or "aba" || scenario == "retired-at-limit" && starts < 4)
                await Point(1);
            else
                Assert.Equal(MvRetirementOutcome.Retired, (await retirement.RetireAsync(view, 1, 2)).Outcome);
        };
        var accessor = new MvOrleansQueryAccessor(client, store, new DefaultServiceIdProvider(),
            fixture.Services.GetRequiredService<IMvStorageInfoProvider>());
        using var caller = ambient
            ? new Transactions.TransactionScope(
                Transactions.TransactionScopeOption.RequiresNew,
                new Transactions.TransactionOptions { IsolationLevel = Transactions.IsolationLevel.RepeatableRead },
                Transactions.TransactionScopeAsyncFlowOption.Enabled)
            : null;
        var transaction = Transactions.Transaction.Current;
        // Establish a snapshot even if only the final accessor read accidentally enlists.
        if (ambient && fixture is PostgresMvFixture)
            Assert.Single(await store.GetEntriesAsync(service, view, 1));

        if (scenario is "pinned" or "inactive")
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => accessor.GetPinnedAsync(projector, service));
        else if (scenario == "moving")
            await Assert.ThrowsAsync<InvalidOperationException>(() => accessor.GetAsync(projector, service));
        else if (scenario == "retired-at-limit")
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => accessor.GetAsync(projector, service));
        else
        {
            var context = await accessor.GetAsync(projector, service);
            Assert.Equal(scenario == "aba" ? 1 : 2, context.ViewVersion);
            using var current = new Transactions.TransactionScope(
                Transactions.TransactionScopeOption.Suppress, Transactions.TransactionScopeAsyncFlowOption.Enabled);
            Assert.Equal(await store.GetActiveAsync(service, view), context.ActivePointer);
            Assert.Equal(context.ActivePointer!.ActiveVersion, Assert.Single(context.Entries).ViewVersion);
        }
        Assert.Same(transaction, Transactions.Transaction.Current);
        Assert.Equal(scenario switch { "pinned" or "inactive" => 1, "moving" or "retired-at-limit" => 4, _ => 2 }, starts);
    }

    public class QueryProxy : DispatchProxy
    {
        internal Func<string, IMaterializedViewGrain>? GetGrain { get; set; }
        internal Func<Task>? Start { get; set; }
        protected override object Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "GetGrain" => GetGrain!((string)args![0]!),
            "EnsureStartedAsync" => Start!(),
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    [SkippableFact]
    public Task CallerTransactions() => MvGenerationSwitchAssertions.TransactionsAsync(fixture);

    [SkippableTheory]
    [InlineData("legacy", true)]
    [InlineData("legacy", false)]
    [InlineData("activate", true)]
    [InlineData("activate", false)]
    [InlineData("force", true)]
    [InlineData("force", false)]
    [InlineData("register", true)]
    [InlineData("register", false)]
    [InlineData("initialize", true)]
    [InlineData("initialize", false)]
    public Task RetirementSerializesWithOtherHosts(string operation, bool retireFirst) =>
        MvGenerationSwitchAssertions.RaceAsync(fixture, operation, retireFirst);
}

internal static partial class MvGenerationSwitchAssertions
{
    private static MvGenerationCoordinator Operator(MultiProviderFixtureBase fixture, IMvRegistryStore store) =>
        new(fixture.Executor, store, Options.Create(new MvOptions { ServiceId = ServiceId, EnableVersionRetirement = true }));

    internal static async Task RetirementAsync(MultiProviderFixtureBase fixture)
    {
        var (store, disabled) = await PrepareAsync(fixture);
        var coordinator = Operator(fixture, store);
        async Task Expect(MvRetirementOutcome outcome, int version = 1, int expected = 2)
        {
            var result = await coordinator.RetireAsync(ViewName, version, expected);
            Assert.Equal(outcome, result.Outcome);
            Assert.DoesNotContain("private", result.Message);
        }

        Assert.Equal(MvRetirementOutcome.RejectedNotEnabled, (await disabled.RetireAsync(ViewName, 1, 2)).Outcome);
        await RegisterAsync(store, 1, true);
        await RegisterAsync(store, 2, true);
        await RegisterAsync(store, 1, true, serviceId: "another");
        await Expect(MvRetirementOutcome.RejectedNoActiveVersion);
        Assert.Equal(MvRetirementOutcome.Aborted,
            (await coordinator.RetireAsync(ViewName, 1, 2, cancellationToken: new CancellationToken(true))).Outcome);
        await store.SetActiveAsync(ServiceId, ViewName, 2);
        await Expect(MvRetirementOutcome.RejectedActiveVersion, 2);
        await Expect(MvRetirementOutcome.RejectedActiveMismatch, expected: 3);
        await Expect(MvRetirementOutcome.NotFound, 3);
        var oldTimestamp = DateTimeOffset.UtcNow.AddDays(-1);
        foreach (var row in await store.GetEntriesAsync(ServiceId, ViewName, 1))
            await store.RegisterAsync(row with { LastUpdated = oldTimestamp });
        var before = await store.GetEntriesAsync(ServiceId, ViewName, 1);
        var restore = MvActiveStatusRestoreRequest.FromEntries(ServiceId, ViewName, 1, 1, before);
        var entry = before[0];
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(entry with { Status = MvStatus.Retired }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateStatusAsync(ServiceId, ViewName, 1, MvStatus.Retired));
        try
        {
            MvLifecycleTestHooks.RetirementCommit.Value = sent =>
            {
                if (!sent) throw new InvalidOperationException("private");
            };
            await Expect(MvRetirementOutcome.Aborted);
            Assert.All(await store.GetEntriesAsync(ServiceId, ViewName, 1), row => Assert.Equal(MvStatus.Ready, row.Status));
            MvLifecycleTestHooks.RetirementCommit.Value = sent =>
            {
                if (sent) throw new IOException("private");
            };
            await Expect(MvRetirementOutcome.CommitUnknown);
        }
        finally
        {
            MvLifecycleTestHooks.RetirementCommit.Value = null;
        }
        var committed = await store.GetEntriesAsync(ServiceId, ViewName, 1);
        Assert.All(committed, row => Assert.True(row.LastUpdated > oldTimestamp.AddHours(1)));
        await Expect(MvRetirementOutcome.Retired);
        await Expect(MvRetirementOutcome.Retired);
        Assert.Equal(committed, await store.GetEntriesAsync(ServiceId, ViewName, 1));
        await Expect(MvRetirementOutcome.RejectedActiveMismatch, expected: 3);
        await store.UpdateStatusAsync(ServiceId, ViewName, 1, MvStatus.Ready);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => store.RegisterAsync(entry));
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => store.RegisterAsync(entry with { LogicalTable = "extra" }));
        Assert.False((await store.TryRestoreActiveStatusAsync(restore)).Succeeded);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => coordinator.PrepareGenerationAsync(new Host(1)));
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => coordinator.SwitchAsync(new Host(1)));
        Assert.False((await coordinator.ForceReverseAsync(new Host(1), 2, 1, "reverse")).Succeeded);
        var after = await store.GetEntriesAsync(ServiceId, ViewName, 1);
        Assert.Equal(2, after.Count);
        Assert.All(after, row => Assert.Equal(MvStatus.Retired, row.Status));
        Assert.All(await store.GetEntriesAsync("another", ViewName, 1), row => Assert.Equal(MvStatus.Ready, row.Status));
    }

    internal static async Task TransactionsAsync(MultiProviderFixtureBase fixture)
    {
        var (store, _) = await PrepareAsync(fixture);
        await RegisterAsync(store, 1, true);
        var entry = (await store.GetEntriesAsync(ServiceId, ViewName, 1))[0];
        await using var connection = await fixture.OpenConnectionAsync();
        async Task Check(IsolationLevel level, Type? rejection, string? setup = null)
        {
            await using var tx = await connection.BeginTransactionAsync(level);
            if (setup != null) await connection.ExecuteAsync(setup, transaction: tx);
            Task Register() => store.RegisterAsync(entry, tx);
            Task Point() => store.SetActiveAsync(ServiceId, ViewName, 1, tx);
            if (rejection is null)
            {
                if (fixture.DatabaseTypeForTests == MvDbType.Postgres)
                    Assert.Equal("read committed", await connection.ExecuteScalarAsync<string>("SHOW transaction_isolation", transaction: tx));
                await Register();
                await Point();
            }
            else
            {
                await Assert.ThrowsAsync(rejection, Register);
                await Assert.ThrowsAsync(rejection, Point);
            }
            await tx.RollbackAsync();
        }
        switch (fixture.DatabaseTypeForTests)
        {
            case MvDbType.Postgres:
                await Check(IsolationLevel.RepeatableRead, typeof(InvalidOperationException), "SELECT * FROM sekiban_mv_registry");
                await Check(IsolationLevel.ReadCommitted, typeof(InvalidOperationException),
                    "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ");
                await connection.ExecuteAsync("SET default_transaction_isolation = 'repeatable read'");
                await Check(IsolationLevel.Unspecified, null);
                await store.SetActiveAsync(ServiceId, ViewName, 2);
                await using (var stale = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead))
                {
                    await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sekiban_mv_registry", transaction: stale);
                    Assert.Equal(MvRetirementOutcome.Retired, (await Operator(fixture, store).RetireAsync(ViewName, 1, 2)).Outcome);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        store.RegisterAsync(entry with { LogicalTable = "late" }, stale));
                }
                break;
            case MvDbType.SqlServer:
                foreach (var level in new[] { IsolationLevel.RepeatableRead, IsolationLevel.Snapshot, IsolationLevel.ReadUncommitted })
                    await Check(level, typeof(InvalidOperationException));
                await Check(IsolationLevel.ReadCommitted, typeof(InvalidOperationException),
                    "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED");
                await Check(IsolationLevel.ReadCommitted, null);
                break;
            case MvDbType.MySql:
                await Check(IsolationLevel.ReadCommitted, typeof(NotSupportedException));
                await store.SetActiveAsync(ServiceId, ViewName, 2);
                Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT GET_LOCK('sekiban_mv_initialization', 1)"));
                try
                {
                    MvLifecycleTestHooks.MySqlLockWaitSeconds.Value = 0;
                    var result = await Operator(fixture, store).RetireAsync(ViewName, 1, 2);
                    Assert.Equal(MvRetirementOutcome.Aborted, result.Outcome);
                }
                finally
                {
                    MvLifecycleTestHooks.MySqlLockWaitSeconds.Value = null;
                    await connection.ExecuteAsync("DO RELEASE_LOCK('sekiban_mv_initialization')");
                }
                break;
            case MvDbType.Sqlite:
                await Check(IsolationLevel.Serializable, null);
                break;
        }
    }

    internal static async Task RaceAsync(MultiProviderFixtureBase fixture, string operation, bool retireFirst)
    {
        var (store, _) = await PrepareAsync(fixture);
        await RegisterAsync(store, 1, true);
        await RegisterAsync(store, 2, true);
        await store.SetActiveAsync(ServiceId, ViewName, 2);
        var entry = (await store.GetEntriesAsync(ServiceId, ViewName, 1))[0];
        var activation = CreateActivationRequest(1, 2, MvSwitchKind.Reverse, entry.CurrentCheckpointTruth, entry.TargetCheckpointTruth);
        var reverse = new MvForcedReverseRequest(ServiceId, ViewName, 1, 2, 1, 2, MvStatus.Ready, "rollback", DateTimeOffset.UtcNow);
        async Task<bool> Compete()
        {
            try
            {
                switch (operation)
                {
                    case "activate": return (await store.TryActivateAsync(activation)).Succeeded;
                    case "force": return (await store.TryForceReverseAsync(reverse)).Succeeded;
                    case "legacy": await store.SetActiveAsync(ServiceId, ViewName, 1); break;
                    case "register": await store.RegisterAsync(entry with { LogicalTable = "extra" }); break;
                    case "initialize": await fixture.Executor.InitializeAsync(new Host(1), ServiceId); break;
                }
                return true;
            }
            catch (MvVersionRetiredException) { return false; }
        }

        var coordinator = Operator(fixture, store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var barrier = MvLifecycleTestHooks.PushAfterRegistryLock(async (point, ct) =>
        {
            if (retireFirst != (point == MvLifecycleLockPoint.Retirement)) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        });
        Task<MvRetirementResult> Retire() => coordinator.RetireAsync(ViewName, 1, 2);
        var retirement = retireFirst ? Task.Run(Retire) : null;
        var competitor = retireFirst ? null : Task.Run(Compete);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // When activation holds the rows, retirement can still take the initialization lock.
            // Wait for the first lock that the two operations actually share, in either order.
            var contested = fixture.DatabaseTypeForTests == MvDbType.Sqlite ? LockKind.SqliteWriter
                : operation is "activate" or "force" ? LockKind.Registry : LockKind.Initialization;
            using var observe = MvLifecycleTestHooks.PushLockAttempt(kind =>
            {
                if (kind == contested) attempted.TrySetResult();
            });
            retirement ??= Task.Run(Retire);
            competitor ??= Task.Run(Compete);
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(retirement.IsCompleted);
            Assert.False(competitor.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal(!retireFirst, await competitor);
        var staysActive = !retireFirst && operation is "legacy" or "activate" or "force";
        Assert.Equal(staysActive ? MvRetirementOutcome.RejectedActiveMismatch : MvRetirementOutcome.Retired,
            (await retirement).Outcome);
        Assert.Equal(staysActive ? 1 : 2, (await store.GetActiveAsync(ServiceId, ViewName))!.ActiveVersion);
        Assert.All(await store.GetEntriesAsync(ServiceId, ViewName, 1),
            row => Assert.Equal(!staysActive, row.Status == MvStatus.Retired));
    }
}

public abstract partial class MvApplyRegistryGuardTests
{
    private MvGenerationCoordinator Retirement(IMvExecutor executor, IMvRegistryStore store) =>
        new(executor, store, Options.Create(new MvOptions { EnableVersionRetirement = true, ServiceId = Service }));

    private sealed class CheckMySqlOwner(IMvRegistryStore inner, MultiProviderFixtureBase database)
        : LegacyRegistryDecorator(inner)
    {
        public bool Checked { get; private set; }

        public override async Task RegisterAsync(MvRegistryEntry entry, IDbTransaction? tx = null, CancellationToken ct = default)
        {
            await using var other = await database.OpenConnectionAsync();
            await using var foreign = await other.BeginTransactionAsync(ct);
            await Assert.ThrowsAsync<NotSupportedException>(() => Inner.RegisterAsync(entry, foreign, ct));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                Inner.SetActiveAsync(entry.ServiceId, entry.ViewName, entry.ViewVersion, foreign, ct));
            await base.RegisterAsync(entry, tx, ct);
            Checked = true;
        }
    }

    private sealed class EmptyOnce(IMvRegistryStore store, Func<Task>? beforeEnsure = null) : LegacyRegistryDecorator(store)
    {
        private bool _empty = true;
        public int Registrations { get; private set; }

        public override async Task EnsureInfrastructureAsync(CancellationToken ct = default)
        {
            if (beforeEnsure is not null) await beforeEnsure();
            await base.EnsureInfrastructureAsync(ct);
        }

        public override Task RegisterAsync(MvRegistryEntry entry, IDbTransaction? tx = null, CancellationToken ct = default)
        {
            Registrations++;
            return base.RegisterAsync(entry, tx, ct);
        }

        public override Task<IReadOnlyList<MvRegistryEntry>> GetEntriesAsync(
            string service, string view, int version, CancellationToken ct = default)
        {
            if (!_empty) return base.GetEntriesAsync(service, view, version, ct);
            _empty = false;
            return Task.FromResult<IReadOnlyList<MvRegistryEntry>>([]);
        }
    }

    [SkippableFact]
    public async Task RetirementWinsAgainstStaleEmptyRegistryRead()
    {
        var (_, host, _) = await PrepareAsync(MvInitializationMode.CreateOrEnsure);
        var cs = fixture.ConnectionStringForTests;
        if (fixture.DatabaseTypeForTests == MvDbType.Postgres)
            cs = new Npgsql.NpgsqlConnectionStringBuilder(cs)
            {
                Options = @"-c default_transaction_isolation=repeatable\ read"
            }.ConnectionString;
        IMvExecutor Decorated(EmptyOnce store)
        {
            var options = Options.Create(new MvOptions { ServiceId = Service });
            return fixture.DatabaseTypeForTests == MvDbType.Postgres
                ? new PostgresMvExecutor(fixture.EventStoreFactory, store, options, NullLogger<PostgresMvExecutor>.Instance, cs)
                : CreateExecutor(MvInitializationMode.CreateOrEnsure, registry: store);
        }
        if (fixture.DatabaseTypeForTests == MvDbType.MySql)
        {
            var decorator = new CheckMySqlOwner(Registry, fixture);
            await CreateExecutor(MvInitializationMode.CreateOrEnsure, registry: decorator).InitializeAsync(host, Service);
            Assert.True(decorator.Checked);
        }
        var fresh = new EmptyOnce(Registry);
        await Decorated(fresh).ApplySerializableEventsAsync(host, [], Service);
        Assert.True(fresh.Registrations > 0);

        await Registry.SetActiveAsync(Service, host.ViewName, 2);
        var retired = false;
        var stale = new EmptyOnce(Registry, async () =>
        {
            // Preliminary inspection saw live rows. Commit before either initialization lock.
            var result = await Retirement(fixture.Executor, Registry).RetireAsync(host.ViewName, 1, 2);
            Assert.Equal(MvRetirementOutcome.Retired, result.Outcome);
            retired = true;
        });
        await Assert.ThrowsAsync<MvVersionRetiredException>(() =>
            Decorated(stale).ApplySerializableEventsAsync(host, [], Service));
        Assert.True(retired);
        Assert.Equal(0, stale.Registrations);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => Decorated(fresh).InitializeAsync(host, Service));
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RetirementBetweenReadAndApplyLock(bool legacy, bool catchUp)
    {
        var (executor, host, events) = await PrepareAsync(MvInitializationMode.VerifyAndExecute);
        await Registry.UpdateStatusAsync(Service, host.ViewName, 1, MvStatus.Ready);
        await Registry.SetActiveAsync(Service, host.ViewName, 2);
        var snapshot = await EntriesAsync(host);
        if (legacy)
        {
            var decorator = new LegacyRegistryDecorator(Registry);
            executor = CreateExecutor(MvInitializationMode.VerifyAndExecute, registry: decorator);
            Assert.Equal(MvRetirementOutcome.NotSupported,
                (await Retirement(executor, decorator).RetireAsync(host.ViewName, 1, 2)).Outcome);
        }
        using var hook = MvLifecycleTestHooks.PushBeforeApplyTransaction(async (_, ct) =>
        {
            var result = await Retirement(fixture.Executor, Registry).RetireAsync(host.ViewName, 1, 2, Service, ct);
            Assert.Equal(MvRetirementOutcome.Retired, result.Outcome);
        });
        Task<MvCatchUpResult> Apply() => catchUp ? CompleteAsync(executor, host, events, snapshot)
            : StreamAsync(executor, host, events, snapshot);
        if (legacy)
            Assert.Equal(2, (await Apply()).AppliedEvents);
        else
            await Assert.ThrowsAsync<MvVersionRetiredException>(Apply);
        await AssertCountsAsync(host, legacy ? 2 : 0);
        Assert.All(await EntriesAsync(host), e => Assert.Equal(MvStatus.Retired, e.Status));
    }

    [SkippableTheory]
    [InlineData(MvStatus.Ready)]
    [InlineData(MvStatus.CatchingUp)]
    public async Task RetirementDuringEmptyCatchUpCompletion(MvStatus status)
    {
        var (executor, host, _) = await PrepareAsync(MvInitializationMode.CreateOrEnsure);
        await Registry.UpdateStatusAsync(Service, host.ViewName, 1, status);
        await Registry.SetActiveAsync(Service, host.ViewName, 2);
        var before = Assert.Single(await EntriesAsync(host));
        Assert.Equal(status, before.Status);
        Assert.False(before.CurrentCheckpointTruth.IsKnown);

        // The empty read has completed. Pause before the transaction that would establish known-zero.
        IReadOnlyList<MvRegistryEntry>? tombstone = null;
        using var hook = MvLifecycleTestHooks.PushBeforeApplyTransaction(async (_, ct) =>
        {
            var other = CreateExecutor(MvInitializationMode.CreateOrEnsure);
            var retirement = await Retirement(other, Registry).RetireAsync(host.ViewName, 1, 2, Service, ct);
            Assert.Equal(MvRetirementOutcome.Retired, retirement.Outcome);
            tombstone = await EntriesAsync(host);
        });
        var result = await ((IMvOrleansCatchUpExecutor)executor).CatchUpOnceForOrleansAsync(host, Service, Token);
        Assert.Equal(MvCatchUpOutcome.Retired, result.Outcome);
        Assert.Equal(MvStatus.Retired, result.ProjectionStatus!.Status);
        Assert.False(result.IsFailure);
        Assert.Equal(0, result.AppliedEvents);
        Assert.NotNull(tombstone);
        var retired = Assert.Single(tombstone);
        Assert.Equal(MvStatus.Retired, retired.Status);
        Assert.False(retired.CurrentCheckpointTruth.IsKnown);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() =>
            ((IMvActivationExecutor)executor).TryActivateAsync(host, Service, Token));
        Assert.Equal(tombstone, await EntriesAsync(host));
        Assert.Equal(2, (await Registry.GetActiveAsync(Service, host.ViewName))!.ActiveVersion);
    }

    private sealed class RejectInitialization(string view) : IMvSqlStatementPolicy
    {
        public ValueTask<MvSqlPolicyDecision> EvaluateAsync(MvSqlStatementContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(context.ViewName == view && context.Phase == MvSqlStatementPhase.Initialization
                ? MvSqlPolicyDecision.Reject("Initialization denied")
                : MvSqlPolicyDecision.Allow());
    }

    private sealed class ThrowingProjector : IMaterializedViewProjector
    {
        public string ViewName => VerifiedBatchCounterProjector.View;
        public int ViewVersion => 1;
        public Task InitializeAsync(IMvInitContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Obsolete initializer");
        public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
            Events.Event ev, IMvApplyContext context, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementRemovesOnlyTheOldRegistrationFromWorkerCycles(bool throws)
    {
        var (_, retired, _) = await PrepareAsync(MvInitializationMode.CreateOrEnsure);
        var executor = CreateExecutor(MvInitializationMode.CreateOrEnsure, policy: new RejectInitialization(retired.ViewName));
        if (throws)
        {
            retired = new NativeMvApplyHost(new ThrowingProjector(), fixture.DomainTypes.EventTypes, fixture.DatabaseTypeForTests);
            await Assert.ThrowsAsync<InvalidOperationException>(() => executor.InitializeAsync(retired, Service));
        }
        else
            await Assert.ThrowsAsync<MvSqlPolicyRejectedException>(() => executor.InitializeAsync(retired, Service));
        await Registry.SetActiveAsync(Service, retired.ViewName, 2);
        Assert.Equal(MvRetirementOutcome.Retired,
            (await Retirement(executor, Registry).RetireAsync(retired.ViewName, 1, 2)).Outcome);
        var live = new NativeMvApplyHost(new CrossProviderWeatherForecastMvV1(),
            fixture.DomainTypes.EventTypes, fixture.DatabaseTypeForTests);
        var factory = new RetirementHosts(retired, live);
        var options = Options.Create(new MvOptions
        {
            ServiceId = Service, MaxConsecutiveFailuresBeforeStop = 1, PollInterval = TimeSpan.FromMilliseconds(10)
        });
        var log = new RetirementLog();
        using var worker = new MvCatchUpWorker(factory, executor, options, log);
        await worker.StartAsync(Token);
        await log.Removed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await factory.NextCycle.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(Token);
        Assert.False(worker.ExecuteTask!.IsFaulted);
        Assert.Equal(1, factory.FirstHostCalls);
        Assert.NotEmpty(await EntriesAsync(live));
        Assert.All(await EntriesAsync(retired), row => Assert.Equal(MvStatus.Retired, row.Status));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementPrecedesVerificationAndHostResolutionEvenAfterManualCleanup(bool malformed)
    {
        var (executor, host, events) = await PrepareAsync(MvInitializationMode.CreateOrEnsure);
        var live = new NativeMvApplyHost(new CrossProviderWeatherForecastMvV1(),
            fixture.DomainTypes.EventTypes, fixture.DatabaseTypeForTests);
        await executor.InitializeAsync(live, Service);
        await using var connection = await fixture.OpenConnectionAsync();
        if (malformed)
            await connection.ExecuteAsync("""
                UPDATE sekiban_mv_registry SET current_checkpoint_truth = '{}'
                WHERE service_id = @Service AND view_name = @ViewName AND view_version = 1
                """, new { Service, host.ViewName });
        await Registry.SetActiveAsync(Service, host.ViewName, 2);
        var coordinator = Retirement(executor, Registry);
        Assert.Equal(MvRetirementOutcome.Retired,
            (await coordinator.RetireAsync(host.ViewName, 1, 2)).Outcome);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => coordinator.PrepareGenerationAsync(host));
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => coordinator.SwitchAsync(host));
        var reverse = await coordinator.ForceReverseAsync(host, 2, 1, "rollback");
        Assert.False(reverse.Succeeded);
        Assert.Equal(MvActivationFailureReason.UnsafeLifecycle, reverse.FailureReason);

        var before = malformed ? null : await EntriesAsync(host);
        var table = VerifiedBatchSafetySupport.CounterTableName();
        await connection.ExecuteAsync($"DROP TABLE {table}");
        foreach (var mode in Enum.GetValues<MvInitializationMode>())
        {
            var current = CreateExecutor(mode);
            await Assert.ThrowsAsync<MvVersionRetiredException>(() => current.InitializeAsync(host, Service));
            if (mode != MvInitializationMode.VerifyOnly)
            {
                await Assert.ThrowsAsync<MvVersionRetiredException>(() => current.CatchUpOnceAsync(host, Service));
                await Assert.ThrowsAsync<MvVersionRetiredException>(() => current.ApplySerializableEventsAsync(host, events, Service));
                var result = await ((IMvOrleansCatchUpExecutor)current).CatchUpOnceForOrleansAsync(host, Service, Token);
                Assert.Equal(MvCatchUpOutcome.Retired, result.Outcome);
                Assert.False(result.IsFailure);
            }

            var options = Options.Create(new MvOptions
            {
                ServiceId = Service, InitializationMode = mode, PollInterval = TimeSpan.FromMilliseconds(10),
                SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced, SqlStatementPolicy = new RecordingAllowPolicy()
            });
            var grain = new MaterializedViewGrain(new RetirementHosts(), current, Registry, null!, options,
                NullLogger<MaterializedViewGrain>.Instance, MvGrainKey.Build(Service, host.ViewName, 1));
            await grain.EnsureStartedAsync();
            await grain.RefreshAsync();
            var status = await grain.GetStatusAsync();
            Assert.Equal(MvStatus.Retired, status.Status);
            Assert.False(status.IsCatchUpActive || status.CatchUpHalted);
            Assert.Null(status.LastError);

            var factory = new RetirementHosts(host, live);
            var stopped = new RetirementLog();
            using var worker = new MvCatchUpWorker(factory, current, options, stopped);
            await worker.StartAsync(Token);
            await stopped.Removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (mode == MvInitializationMode.VerifyOnly)
                await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
            else
                await factory.NextCycle.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await worker.StopAsync(Token);
            Assert.False(worker.ExecuteTask!.IsFaulted);
            await worker.RunCatchUpCycleAsync(Token);
            Assert.Equal(1, factory.FirstHostCalls);
            Assert.True(factory.Calls >= 2);
            if (before is not null) Assert.Equal(before, await EntriesAsync(host));
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => connection.ExecuteAsync($"SELECT * FROM {table}"));
        }
    }

    [SkippableTheory]
    [InlineData(MvInitializationMode.VerifyOnly, "status")]
    [InlineData(MvInitializationMode.VerifyOnly, "refresh")]
    [InlineData(MvInitializationMode.VerifyOnly, "poll")]
    [InlineData(MvInitializationMode.VerifyAndExecute, "refresh")]
    public async Task StartedGrainObservesExternalRetirement(MvInitializationMode mode, string trigger)
    {
        var (executor, host, _) = await PrepareAsync(mode);
        var interval = TimeSpan.FromMinutes(1);
        var now = DateTimeOffset.UtcNow;
        var options = Options.Create(new MvOptions
        {
            ServiceId = Service, InitializationMode = mode, PollInterval = interval,
            SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced, SqlStatementPolicy = new RecordingAllowPolicy()
        });
        var grain = new MaterializedViewGrain(new RetirementHosts(host), executor, Registry, null!, options,
            NullLogger<MaterializedViewGrain>.Instance, MvGrainKey.Build(Service, host.ViewName, 1),
            mode == MvInitializationMode.VerifyOnly ? null : host) { UtcNow = () => now };
        await grain.EnsureStartedAsync();
        Assert.True((await grain.GetStatusAsync()).Started);

        var client = DispatchProxy.Create<IClusterClient, MvRetirementTests.QueryProxy>();
        ((MvRetirementTests.QueryProxy)(object)client).GetGrain = _ => grain;
        var accessor = new MvOrleansQueryAccessor(client, Registry, new DefaultServiceIdProvider(),
            fixture.Services.GetRequiredService<IMvStorageInfoProvider>());
        var projector = new VerifiedBatchCounterProjector(VerifiedBatchQuerySurface.Rows, false);
        await accessor.GetPinnedAsync(projector, Service);

        await Registry.SetActiveAsync(Service, host.ViewName, 2);
        var coordinator = Retirement(CreateExecutor(MvInitializationMode.CreateOrEnsure), Registry);
        Assert.Equal(MvRetirementOutcome.Retired, (await coordinator.RetireAsync(host.ViewName, 1, 2)).Outcome);
        await Assert.ThrowsAsync<MvVersionRetiredException>(() => accessor.GetPinnedAsync(projector, Service));
        Assert.False(grain.IsRetired);

        if (trigger == "status")
        {
            now += interval - TimeSpan.FromTicks(1);
            Assert.NotEqual(MvStatus.Retired, (await grain.GetStatusAsync()).Status);
            now += TimeSpan.FromTicks(1);
            Assert.Equal(MvStatus.Retired, (await grain.GetStatusAsync()).Status);
            Assert.False(grain.IsRetired);
            await grain.EnsureStartedAsync();
            Assert.True(grain.IsRetired);
        }
        else if (trigger == "poll")
        {
            now += interval - TimeSpan.FromTicks(1);
            await grain.EnsureStartedAsync();
            Assert.False(grain.IsRetired);
            now += TimeSpan.FromTicks(1);
            await grain.EnsureStartedAsync();
            Assert.True(grain.IsRetired);
        }
        else if (trigger == "refresh")
        {
            await grain.RefreshAsync();
            Assert.True(grain.IsRetired);
        }

        var status = await grain.GetStatusAsync();
        Assert.Equal(MvStatus.Retired, status.Status);
        Assert.False(status.IsCatchUpActive || status.CatchUpHalted);
        Assert.Null(status.LastError);
    }

    protected async Task CheckDirtyRetirementAsync()
    {
        const MvInitializationMode mode = MvInitializationMode.VerifyOnly;
        var (_, host, _) = await PrepareAsync(mode);
        var dirty = await MySqlMvRetirementTests.DirtyReaderAsync(fixture.ConnectionStringForTests);
        var executor = CreateExecutor(mode, registry: dirty);
        var options = Options.Create(new MvOptions { ServiceId = Service, InitializationMode = mode });
        var hosts = new RetirementHosts(host);
        var grain = new MaterializedViewGrain(hosts, executor, dirty, null!, options,
            NullLogger<MaterializedViewGrain>.Instance, MvGrainKey.Build(Service, host.ViewName, 1));
        var log = new RetirementLog();
        using var worker = new MvCatchUpWorker(hosts, executor, options, log);
        await using var writer = await fixture.OpenConnectionAsync();
        await using var tx = await writer.BeginTransactionAsync(Token);
        await writer.ExecuteAsync("""
            UPDATE sekiban_mv_registry SET status = 'retired'
            WHERE service_id = @Service AND view_name = @ViewName AND view_version = 1
            """, new { Service, host.ViewName }, tx);
        Assert.Equal(MvStatus.Retired, Assert.Single(await dirty.GetEntriesAsync(Service, host.ViewName, 1)).Status);
        await grain.EnsureStartedAsync();
        await worker.StartAsync(Token);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await tx.RollbackAsync(Token);
        Assert.NotEqual(MvStatus.Retired, (await grain.GetStatusAsync()).Status);
        Assert.False(log.Removed.Task.IsCompleted);
        Assert.Equal(2, hosts.Calls);
    }

    private sealed class RetirementLog : ILogger<MvCatchUpWorker>
    {
        public TaskCompletionSource Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (format(state, error).Contains("Stopped retired", StringComparison.Ordinal)) Removed.TrySetResult();
        }
    }

    private sealed class RetirementHosts(params IMvApplyHost[] hosts) : IMvApplyHostFactory
    {
        public int Calls { get; private set; }
        public int FirstHostCalls { get; private set; }
        public TaskCompletionSource NextCycle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<MvApplyHostRegistration> GetRegistrations() =>
            hosts.Select(host => new MvApplyHostRegistration(host.ViewName, host.ViewVersion)).ToList();
        public IMvApplyHost Create(string viewName, int viewVersion)
        {
            Calls++;
            var host = hosts.Single(item => item.ViewName == viewName && item.ViewVersion == viewVersion);
            if (ReferenceEquals(hosts[0], host)) FirstHostCalls++;
            if (Calls >= 4) NextCycle.TrySetResult();
            return host;
        }
    }
}
