using System.Collections.Concurrent;
using Dcb.Domain;
using Dcb.Domain.Student;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.TestSupport;
using Xunit;

namespace Sekiban.Dcb.Postgres.Tests;

/// <summary>SEK-G223: the hosted initializer creates the event tables also when other tables exist already.</summary>
[Collection("PostgresTests")]
public sealed class PostgresDatabaseInitializerTests(PostgresTestFixture fixture) : IAsyncLifetime
{
    private static readonly string[] ModelTables =
    [
        "dcb_events", "dcb_multi_projection_states", "dcb_tag_head_enablement_epochs",
        "dcb_tag_head_violations", "dcb_tag_heads", "dcb_tags"
    ];

    private static readonly string[] TablesWithStatus =
        [.. ModelTables.Append("dcb_projection_statuses").Order(StringComparer.Ordinal)];

    private readonly string _database = $"init_{Guid.NewGuid():N}";
    private string _connectionString = "";

    public async Task InitializeAsync()
    {
        await ExecuteAsync(fixture.ConnectionString, $"CREATE DATABASE {_database}");
        _connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = _database,
            Pooling = false
        }.ConnectionString;
    }

    public Task DisposeAsync() =>
        ExecuteAsync(fixture.ConnectionString, $"DROP DATABASE {_database} WITH (FORCE)");

    [Fact]
    public async Task ProjectionStatusTableFirst_CreatesModelTables()
    {
        await using var provider = CreateProvider();
        await provider.ProvisionProjectionStatusSchemaAsync();

        await StartAsync(provider);

        Assert.Equal(TablesWithStatus, await TablesAsync());
        await WriteEventAsync(provider);
        Assert.Equal(1, await EventCountAsync(provider));
    }

    [Fact]
    public async Task ForeignTableFirst_CreatesModelTables()
    {
        await ExecuteAsync(_connectionString, "CREATE TABLE app_settings (id int)");
        await using var provider = CreateProvider();

        await StartAsync(provider);

        string[] expected = ["app_settings", .. ModelTables];
        Assert.Equal(expected, await TablesAsync());
        await WriteEventAsync(provider);
        Assert.Equal(1, await EventCountAsync(provider));
    }

    [Fact]
    public async Task EmptyDatabase_SecondStartKeepsEvents()
    {
        await using var provider = CreateProvider();
        await StartAsync(provider);
        Assert.Equal(ModelTables, await TablesAsync());
        await WriteEventAsync(provider);

        await StartAsync(provider);

        Assert.Equal(ModelTables, await TablesAsync());
        Assert.Equal(1, await EventCountAsync(provider));
    }

    [Fact]
    public async Task MigratedDatabase_IsLeftToMigrations()
    {
        await using var provider = CreateProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<SekibanDcbDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
        var before = await CatalogAsync();

        await StartAsync(provider);

        Assert.Equal(before, await CatalogAsync());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Theory]
    [InlineData("CREATE TABLE \"__EFMigrationsHistory\" (id int)")]
    [InlineData("CREATE TABLE dcb_tags (id int)")]
    public async Task MigrationHistoryOrPartialModel_CreatesNothing(string sql)
    {
        await ExecuteAsync(_connectionString, sql);
        await using var provider = CreateProvider();
        var before = await CatalogAsync();

        await StartAsync(provider);

        Assert.Equal(before, await CatalogAsync());
    }

    [Fact]
    public async Task ConcurrentStarts_AllFinishWithoutInitializerWarning()
    {
        const int hosts = 4;
        var logs = new WarningRecorder();
        var providers = Enumerable.Range(0, hosts).Select(_ => CreateProvider(logs)).ToArray();
        await providers[0].ProvisionProjectionStatusSchemaAsync();

        // Another host has created the tables but not committed yet: every initializer sees no table and has to wait.
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var context = await providers[0]
                         .GetRequiredService<IDbContextFactory<SekibanDcbDbContext>>().CreateDbContextAsync())
        await using (var command = new NpgsqlCommand(context.Database.GenerateCreateScript(), connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        var starts = Task.WhenAll(providers.Select(StartAsync));
        await WaitForBlockedSessionsAsync(hosts);
        await transaction.CommitAsync();
        await starts.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TablesWithStatus, await TablesAsync());
        Assert.Empty(logs.Messages);
        foreach (var provider in providers) await provider.DisposeAsync();
    }

    private async Task WaitForBlockedSessionsAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await QueryAsync(
                   "SELECT pid::text FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))
               .Length < count)
        {
            Assert.True(DateTime.UtcNow < deadline, "The initializers did not reach the table creation.");
            await Task.Delay(50);
        }
    }

    private ServiceProvider CreateProvider(ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DcbPostgres"] = _connectionString
            })
            .Build());
        services.AddLogging(logging =>
        {
            if (logs is not null) logging.AddProvider(logs);
        });
        services.AddSingleton(DomainType.GetDomainTypes());
        services.AddSekibanDcbPostgresWithAspire();
        return services.BuildServiceProvider();
    }

    private static async Task StartAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(CancellationToken.None);
    }

    private static async Task WriteEventAsync(IServiceProvider provider)
    {
        var id = Guid.NewGuid();
        var written = await provider.GetRequiredService<IEventStore>()
            .WriteEventsAsync([EventTestHelper.CreateEvent(new StudentCreated(id, "Student"), new StudentTag(id))])
            .AsResultBoxAsync();
        Assert.True(written.IsSuccess, written.IsSuccess ? null : written.GetException().ToString());
    }

    private static async Task<int> EventCountAsync(IServiceProvider provider) =>
        (await provider.GetRequiredService<IEventStore>().ReadAllEventsAsync().AsResultBoxAsync()).GetValue().Count();

    private Task<string[]> TablesAsync() =>
        QueryAsync("SELECT tablename::text FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename COLLATE \"C\"");

    private Task<string[]> CatalogAsync() =>
        QueryAsync("SELECT relname || ':' || oid FROM pg_class WHERE relnamespace = 'public'::regnamespace ORDER BY oid");

    private async Task<string[]> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return [.. rows];
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Keeps the warnings of the initializer. EF Core logs the statement that lost the race by itself.</summary>
    private sealed class WarningRecorder : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName.Contains("DatabaseInitializerService", StringComparison.Ordinal)
                ? this
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Messages.Enqueue($"{formatter(state, exception)} {exception?.Message}");
        }

        public void Dispose()
        {
        }
    }
}
