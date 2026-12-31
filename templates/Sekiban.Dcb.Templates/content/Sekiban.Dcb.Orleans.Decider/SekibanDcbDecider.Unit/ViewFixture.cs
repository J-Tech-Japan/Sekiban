using System.Data.Common;
using Dapper;
using Dcb.EventSource;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Testing;
using SekibanDcbDecider.ApiService;
using SekibanDcbDecider.ApiService.Views;
//#if (sqlserver)
using Microsoft.Data.SqlClient;
using Sekiban.Dcb.MaterializedView.SqlServer;
using Testcontainers.MsSql;
//#else
using Npgsql;
using Sekiban.Dcb.MaterializedView.Postgres;
using Testcontainers.PostgreSql;
//#endif

namespace SekibanDcbDecider.Unit;

//#if (sqlserver)
/// <summary>One SQL Server in Docker for all tests of the views. Each test gets a database of its own.</summary>
[SetUpFixture]
public class ViewServer
{
    private static readonly Lazy<Task<MsSqlContainer>> Container = new(StartAsync);

    public static async Task<string> CreateDatabaseAsync()
    {
        var connectionString = await ConnectionStringAsync($"views_{Guid.CreateVersion7():N}");
        await SqlServerDatabase.EnsureExistsAsync(connectionString);
        return connectionString;
    }

    public static async Task<string> ConnectionStringAsync(string database) =>
        new SqlConnectionStringBuilder((await Container.Value).GetConnectionString())
            { InitialCatalog = database, Pooling = false }.ConnectionString;

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (Container.IsValueCreated)
        {
            await (await Container.Value).DisposeAsync();
        }
    }

    private static async Task<MsSqlContainer> StartAsync()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlServerTypes.Register();
        var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        return container;
    }
}
//#else
/// <summary>One PostgreSQL server in Docker for all tests of the views. Each test gets a database of its own.</summary>
[SetUpFixture]
public class ViewServer
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(StartAsync);

    public static async Task<string> CreateDatabaseAsync()
    {
        var connectionString = await ConnectionStringAsync($"views_{Guid.CreateVersion7():N}");
        await PostgresDatabase.EnsureExistsAsync(connectionString);
        return connectionString;
    }

    public static async Task<string> ConnectionStringAsync(string database) =>
        new NpgsqlConnectionStringBuilder((await Container.Value).GetConnectionString())
            { Database = database, Pooling = false }.ConnectionString;

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (Container.IsValueCreated)
        {
            await (await Container.Value).DisposeAsync();
        }
    }

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        var container = new PostgreSqlBuilder("postgres:18.3").Build();
        await container.StartAsync();
        return container;
    }
}
//#endif

/// <summary>Builds one materialized view from a list of events with the executor of the library.</summary>
public sealed class ViewUnderTest<TProjector> : IAsyncDisposable
    where TProjector : class, IMaterializedViewProjector, new()
{
    private readonly string _connectionString;
    private readonly ServiceProvider _services;
    private readonly IMvExecutor _executor;
    private readonly IMvApplyHost _host;

    private ViewUnderTest(string connectionString, IEventStore store)
    {
        _connectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(DomainType.GetDomainTypes());
        services.AddSingleton(DomainType.GetDomainTypes().EventTypes);
        services.AddSingleton(store);
        services.AddSekibanDcbMaterializedView(options =>
        {
            options.AllowDefaultServiceId = true;
            options.SafeWindowMs = 0;
        });
        services.AddMaterializedView<TProjector>();
        //#if (sqlserver)
        services.AddSekibanDcbMaterializedViewSqlServer(connectionString, registerHostedWorker: false);
        //#else
        services.AddSekibanDcbMaterializedViewPostgres(connectionString, registerHostedWorker: false);
        //#endif
        _services = services.BuildServiceProvider();
        _executor = _services.GetRequiredService<IMvExecutor>();
        var projector = new TProjector();
        _host = _services.GetRequiredService<IMvApplyHostFactory>().Create(projector.ViewName, projector.ViewVersion);
    }

    public static async Task<ViewUnderTest<TProjector>> BuildAsync(IEventStore store)
    {
        var view = new ViewUnderTest<TProjector>(await ViewServer.CreateDatabaseAsync(), store);
        await view._executor.InitializeAsync(view._host);
        await view.CatchUpAsync();
        return view;
    }

    public static async Task<ViewUnderTest<TProjector>> BuildAsync(IEnumerable<IEventPayload> events)
    {
        var store = new InMemoryEventStore(DomainType.GetDomainTypes().EventTypes);
        // Each event gets a later position than the one before.
        var time = DateTime.UtcNow.AddHours(-1);
        await store.WriteEventsAsync(events.Select((payload, index) => ToEvent(payload, time.AddMilliseconds(index))).ToList());
        return await BuildAsync(store);
    }

    /// <summary>Two instances of the application create the tables of a new database at the same moment.</summary>
    public static async Task CreateTwiceAtTheSameTimeAsync()
    {
        var connectionString = await ViewServer.CreateDatabaseAsync();
        var store = new InMemoryEventStore(DomainType.GetDomainTypes().EventTypes);
        await using var first = new ViewUnderTest<TProjector>(connectionString, store);
        await using var second = new ViewUnderTest<TProjector>(connectionString, store);
        await Task.WhenAll(
            Task.Run(() => first._executor.InitializeAsync(first._host)),
            Task.Run(() => second._executor.InitializeAsync(second._host)));
        Assert.That(await first.CatchUpAsync(), Is.Zero);
    }

    /// <summary>Applies one more event, which is older than all events in the view.</summary>
    public async Task ApplyOlderAsync(IEventPayload payload)
    {
        var older = ToEvent(payload, DateTime.UtcNow.AddHours(-2));
        await _executor.ApplySerializableEventsAsync(_host, [older.ToSerializableEvent(DomainType.GetDomainTypes().EventTypes)]);
    }

    /// <summary>Forgets how far the view was built, so every event is applied a second time to the same rows.</summary>
    public async Task ApplyEverythingAgainAsync()
    {
        await using var connection = Connect();
        var changed = await connection.ExecuteAsync(
            """
            UPDATE sekiban_mv_registry
            SET current_position = NULL, target_position = NULL, current_checkpoint_truth = NULL,
                target_checkpoint_truth = NULL, last_sortable_unique_id = NULL, applied_event_version = 0;
            """);
        Assert.That(changed, Is.Positive);
        Assert.That(await CatchUpAsync(), Is.Positive);
    }

    public async Task<OpenView> OpenAsync()
    {
        var connection = Connect();
        await connection.OpenAsync();
        var tables = (await connection.QueryAsync<(string Logical, string Physical)>(
            "SELECT logical_table, physical_table FROM sekiban_mv_registry;")).ToDictionary(t => t.Logical, t => t.Physical);
        return new OpenView(connection, name => tables[name]);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    //#if (sqlserver)
    private DbConnection Connect() => new SqlConnection(_connectionString);
    //#else
    private DbConnection Connect() => new NpgsqlConnection(_connectionString);
    //#endif

    private static Event ToEvent(IEventPayload payload, DateTime time) => new(
        payload,
        SortableUniqueId.Generate(time, Guid.CreateVersion7()),
        payload.GetType().Name,
        Guid.CreateVersion7(),
        new EventMetadata("test", "test", "test"),
        []);

    private async Task<int> CatchUpAsync()
    {
        var total = 0;
        for (int applied; (applied = (await _executor.CatchUpOnceAsync(_host)).AppliedEvents) > 0;)
        {
            total += applied;
        }

        return total;
    }
}
