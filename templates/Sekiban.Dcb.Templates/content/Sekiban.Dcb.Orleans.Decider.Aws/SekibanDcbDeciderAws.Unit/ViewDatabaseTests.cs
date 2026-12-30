using Microsoft.Extensions.Configuration;
using Npgsql;
using NUnit.Framework;
using SekibanDcbDeciderAws.ApiService;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.Unit;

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
        var connectionString = new NpgsqlConnectionStringBuilder(await ViewServer.ServerAsync())
            { Database = "Lists \"A\"", Pooling = false }.ConnectionString;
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
