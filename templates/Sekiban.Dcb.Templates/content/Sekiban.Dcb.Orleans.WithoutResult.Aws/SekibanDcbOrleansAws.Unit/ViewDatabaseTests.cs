using Microsoft.Extensions.Configuration;
using Npgsql;
using NUnit.Framework;
using SekibanDcbOrleansAws.ApiService;
using Testcontainers.PostgreSql;

namespace SekibanDcbOrleansAws.Unit;

public class ViewDatabaseTests
{
    private const string Server = "Host=db;Username=app;Password=secret;Database=Orleans";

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
    public async Task InstancesThatStartTogether_CreateTheDatabaseOnce()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.3").Build();
        await container.StartAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
            { Database = ViewDatabase.ConnectionName, Pooling = false }.ConnectionString;
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PostgresDatabase.EnsureExistsAsync(connectionString)));
        await PostgresDatabase.EnsureExistsAsync(connectionString);
        await using var connection = new NpgsqlConnection(connectionString);
        Assert.That(connection.OpenAsync, Throws.Nothing);
    }

    private static IConfiguration Configuration(string? connectionString) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:DcbMaterializedViewPostgres"] = connectionString })
        .Build();
}
