//#if (postgres)
using Microsoft.Extensions.Configuration;
using Npgsql;
using NUnit.Framework;
using SekibanDcbDecider.ApiService;
using SekibanDcbDecider.ApiService.Views;

namespace SekibanDcbDecider.Unit;

public class ViewDatabaseTests
{
    private const string Server = "Host=db;Username=app;Password=secret;Database=Events";

    [Test]
    public void ConfiguredConnectionString_IsUsed() => Assert.That(
        ViewDatabase.ResolveConnectionString(Configuration("Host=views;Database=Lists"), Server), Is.EqualTo("Host=views;Database=Lists"));

    [Test]
    public void WithoutIt_TheExistingServerGetsAnotherDatabase()
    {
        var resolved = new NpgsqlConnectionStringBuilder(ViewDatabase.ResolveConnectionString(Configuration(null), Server));
        Assert.That((resolved.Host, resolved.Username, resolved.Database), Is.EqualTo(("db", "app", "DcbMaterializedViewPostgres")));
    }

    [TestCase(null)]
    [TestCase(" ")]
    public void WithoutAnyServer_TheMessageNamesTheSetting(string? server) => Assert.That(
        () => ViewDatabase.ResolveConnectionString(Configuration(null), server),
        Throws.InvalidOperationException.With.Message.Contains("DcbMaterializedViewPostgres"));

    [Test]
    [Category("Docker")]
    public async Task EnsureExists_CreatesTheDatabaseOnce()
    {
        var connectionString = await ViewServer.ConnectionStringAsync("Lists \"A\"");
        await PostgresDatabase.EnsureExistsAsync(connectionString);
        await PostgresDatabase.EnsureExistsAsync(connectionString);
        await using var connection = new NpgsqlConnection(connectionString);
        Assert.That(connection.OpenAsync, Throws.Nothing);
    }

    private static IConfiguration Configuration(string? connectionString) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:DcbMaterializedViewPostgres"] = connectionString })
        .Build();
}
//#else
using System.Net;
using System.Net.Sockets;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using SekibanDcbDecider.ApiService;
using SekibanDcbDecider.ApiService.Views;
using Testcontainers.MsSql;

namespace SekibanDcbDecider.Unit;

public class ViewDatabaseTests
{
    [Test]
    public void ConfiguredConnectionString_IsUsed() => Assert.That(
        ViewDatabase.ResolveConnectionString(Configuration("Server=views;Database=Lists")), Is.EqualTo("Server=views;Database=Lists"));

    [TestCase(null)]
    [TestCase(" ")]
    public void WithoutIt_TheMessageNamesTheSetting(string? connectionString) => Assert.That(
        () => ViewDatabase.ResolveConnectionString(Configuration(connectionString)),
        Throws.InvalidOperationException.With.Message.Contains("DcbMaterializedViewSqlServer"));

    /// <summary>In Azure the API logs in with its managed identity. A package of its own brings the code for it.</summary>
    [Test]
    public void ManagedIdentity_HasItsProvider() => Assert.That(
        SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryDefault), Is.Not.Null);

    [Test]
    [Category("Docker")]
    public async Task EnsureExists_CreatesTheDatabaseOnce()
    {
        var connectionString = await ViewServer.ConnectionStringAsync("Lists [A] 'B'");
        // Two instances of the application start at the same moment.
        await Task.WhenAll(
            SqlServerDatabase.EnsureExistsAsync(connectionString), SqlServerDatabase.EnsureExistsAsync(connectionString));
        await SqlServerDatabase.EnsureExistsAsync(connectionString);
        Assert.That(await SnapshotIsOnAsync(connectionString), Is.True);
    }

    [Test]
    [Category("Docker")]
    public async Task EnsureExists_ChangesADatabaseThatAnotherToolCreated()
    {
        await using (var master = new SqlConnection(await ViewServer.ConnectionStringAsync("master")))
        {
            await master.ExecuteAsync("CREATE DATABASE CreatedByAspire;");
        }

        var connectionString = await ViewServer.ConnectionStringAsync("CreatedByAspire");
        Assert.That(await SnapshotIsOnAsync(connectionString), Is.False);
        await SqlServerDatabase.EnsureExistsAsync(connectionString);
        Assert.That(await SnapshotIsOnAsync(connectionString), Is.True);
    }

    [Test]
    [Category("Docker")]
    public async Task EnsureExists_WaitsForAServerThatIsStarting()
    {
        var port = FreePort();
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithPortBinding(port, MsSqlBuilder.MsSqlPort)
            .Build();
        var connectionString = new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{port}", UserID = MsSqlBuilder.DefaultUsername, Password = MsSqlBuilder.DefaultPassword,
            InitialCatalog = "Lists", TrustServerCertificate = true, Pooling = false
        }.ConnectionString;

        var waiting = SqlServerDatabase.EnsureExistsAsync(connectionString);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.That(waiting.IsCompleted, Is.False);
        await container.StartAsync();
        await waiting;
        Assert.That(await SnapshotIsOnAsync(connectionString), Is.True);
    }

    [Test]
    [Category("Docker")]
    public async Task ADateColumn_IsReadAsDateOnly()
    {
        SqlMapper.AddTypeHandler(new SqlServerDate());
        await using var connection = new SqlConnection(await ViewServer.ConnectionStringAsync("master"));
        Assert.That(
            await connection.QuerySingleAsync<DateRow>("SELECT @Day AS day", new { Day = new DateOnly(2026, 11, 20) }),
            Is.EqualTo(new DateRow(new DateOnly(2026, 11, 20))));
    }

    private sealed record DateRow(DateOnly Day);

    private static async Task<bool> SnapshotIsOnAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        return await connection.ExecuteScalarAsync<bool>(
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID();");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static IConfiguration Configuration(string? connectionString) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:DcbMaterializedViewSqlServer"] = connectionString })
        .Build();
}
//#endif
