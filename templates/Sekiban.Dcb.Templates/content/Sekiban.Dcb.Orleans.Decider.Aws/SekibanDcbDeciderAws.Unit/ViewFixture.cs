using Dapper;
using Dcb.EventSource;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Testing;
using SekibanDcbDeciderAws.ApiService.Views;
using Testcontainers.PostgreSql;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>One PostgreSQL server in Docker for all tests of the views. Each test gets a database of its own.</summary>
[SetUpFixture]
public class ViewServer
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(StartAsync);

    public static async Task<string> CreateDatabaseAsync()
    {
        var server = (await Container.Value).GetConnectionString();
        var name = $"views_{Guid.CreateVersion7():N}";
        await using var connection = new NpgsqlConnection(server);
        await connection.ExecuteAsync($"CREATE DATABASE {name};");
        return new NpgsqlConnectionStringBuilder(server) { Database = name, Pooling = false }.ConnectionString;
    }

    public static async Task<string> ServerAsync() => (await Container.Value).GetConnectionString();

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
        services.AddSekibanDcbMaterializedViewPostgres(connectionString, registerHostedWorker: false);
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
        await store.WriteEventsAsync(events.Select((payload, index) => new Event(
            payload,
            SortableUniqueId.Generate(time.AddMilliseconds(index), Guid.CreateVersion7()),
            payload.GetType().Name,
            Guid.CreateVersion7(),
            new EventMetadata("test", "test", "test"),
            [])).ToList());
        return await BuildAsync(store);
    }

    /// <summary>Forgets how far the view was built, so every event is applied a second time to the same rows.</summary>
    public async Task ApplyEverythingAgainAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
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
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        var tables = (await connection.QueryAsync<(string Logical, string Physical)>(
            "SELECT logical_table, physical_table FROM sekiban_mv_registry;")).ToDictionary(t => t.Logical, t => t.Physical);
        return new OpenView(connection, name => tables[name]);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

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
