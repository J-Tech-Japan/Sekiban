using System.Data.Common;
using Dapper;
using Dcb.Domain.WithoutResult;
using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult.Enrollment;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dcb.Domain.WithoutResult.Student;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Testing;
using SekibanDcbOrleans.ApiService.Endpoints;
//#if (sqlserver)
using Microsoft.Data.SqlClient;
using Sekiban.Dcb.MaterializedView.SqlServer;
using SekibanDcbOrleans.ApiService;
using Testcontainers.MsSql;
//#else
using Npgsql;
using Sekiban.Dcb.MaterializedView.Postgres;
using Testcontainers.PostgreSql;
//#endif

namespace SekibanDcbOrleans.Unit;

/// <summary>The view of classrooms, students and enrollments, in the database in Docker that the application uses.</summary>
[Category("Docker")]
public class ClassRoomViewTests
{
    private static readonly Guid Math = Guid.CreateVersion7();
    private static readonly Guid Art = Guid.CreateVersion7();
    private static readonly Guid Alice = Guid.CreateVersion7();
    private static readonly Guid Hanako = Guid.CreateVersion7();
    private readonly InMemoryEventStore _store = new(DomainType.GetDomainTypes().EventTypes);
    //#if (sqlserver)
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    //#else
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18.3").Build();
    //#endif
    private ServiceProvider _services = null!;
    private IMvExecutor _executor = null!;
    private IMvApplyHost _view = null!;

    [OneTimeSetUp]
    public async Task BuildTheViewAsync()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        await _container.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(DomainType.GetDomainTypes());
        services.AddSingleton(DomainType.GetDomainTypes().EventTypes);
        services.AddSingleton<IEventStore>(_store);
        services.AddSekibanDcbMaterializedView(options =>
        {
            options.AllowDefaultServiceId = true;
            options.SafeWindowMs = 0;
        });
        services.AddMaterializedView<ClassRoomEnrollmentMvV1>();
        //#if (sqlserver)
        await SqlServerDatabase.EnsureExistsAsync(ConnectionString);
        services.AddSekibanDcbMaterializedViewSqlServer(ConnectionString, registerHostedWorker: false);
        //#else
        services.AddSekibanDcbMaterializedViewPostgres(ConnectionString, registerHostedWorker: false);
        //#endif
        _services = services.BuildServiceProvider();
        _executor = _services.GetRequiredService<IMvExecutor>();
        var projector = new ClassRoomEnrollmentMvV1();
        _view = _services.GetRequiredService<IMvApplyHostFactory>().Create(projector.ViewName, projector.ViewVersion);

        IEventPayload[] events =
        [
            new ClassRoomCreated(Math, "数学 A", 2),
            new ClassRoomCreated(Art, "Art", 5),
            new StudentCreated(Hanako, "山田 花子", 1),
            new StudentCreated(Alice, "alice", 3),
            new StudentEnrolledInClassRoom(Alice, Math),
            new StudentEnrolledInClassRoom(Hanako, Math),
            new StudentEnrolledInClassRoom(Alice, Art),
            new StudentDroppedFromClassRoom(Alice, Math),
            new StudentCreated(new Guid("20000000-0000-4000-8000-000000000001"), "Bob", 1),
            new StudentCreated(new Guid("10000000-0000-4000-8000-000000000002"), "Bob", 1)
        ];
        var time = DateTime.UtcNow.AddHours(-1);
        await _store.WriteEventsAsync(events.Select((payload, index) => ToEvent(payload, time.AddMilliseconds(index))).ToList());
        await _executor.InitializeAsync(_view);
        await CatchUpAsync();
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    [Test, Order(1)]
    public Task ListsShowWhoIsEnrolledWhere() => AssertListsAsync();

    [Test, Order(2)]
    public async Task ApplyingEveryEventAgain_ChangesNothing()
    {
        await using (var connection = Connect())
        {
            await connection.ExecuteAsync(
                """
                UPDATE sekiban_mv_registry
                SET current_position = NULL, target_position = NULL, current_checkpoint_truth = NULL,
                    target_checkpoint_truth = NULL, last_sortable_unique_id = NULL, applied_event_version = 0;
                """);
        }

        Assert.That(await CatchUpAsync(), Is.EqualTo(10));
        await AssertListsAsync();
    }

    [Test, Order(3)]
    public async Task ApplyingAnOlderEvent_ChangesNothing()
    {
        foreach (IEventPayload payload in new IEventPayload[]
                 {
                     new ClassRoomCreated(Math, "Old", 9), new StudentCreated(Alice, "Old", 9), new StudentEnrolledInClassRoom(Alice, Math)
                 })
        {
            var older = ToEvent(payload, DateTime.UtcNow.AddHours(-2));
            await _executor.ApplySerializableEventsAsync(
                _view, [older.ToSerializableEvent(DomainType.GetDomainTypes().EventTypes)]);
        }

        await AssertListsAsync();
    }

    [Test]
    public async Task PagesDoNotOverlap()
    {
        await using var connection = Connect();
        var tables = await TablesAsync(connection);
        var pages = new List<string>();
        for (var offset = 0; offset < 4; offset++)
        {
            pages.AddRange((await connection.ListStudentsAsync(tables["students"], tables["enrollments"], 1, offset, default))
                .Select(student => student.Name + student.StudentId.ToString()[..1]));
        }

        Assert.That(pages, Is.EqualTo(new[] { "Bob1", "Bob2", "alice" + Alice.ToString()[..1], "山田 花子" + Hanako.ToString()[..1] }));
    }
    //#if (sqlserver)

    /// <summary>In Azure the API logs in with its managed identity. A package of its own brings the code for it.</summary>
    [Test]
    public void ManagedIdentity_HasItsProvider() => Assert.That(
        SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryDefault), Is.Not.Null);

    [Test]
    public async Task ADateColumn_IsReadAsDateOnly()
    {
        SqlMapper.AddTypeHandler(new SqlServerDate());
        await using var connection = Connect();
        Assert.That(
            await connection.QuerySingleAsync<DateRow>("SELECT @Day AS day", new { Day = new DateOnly(2026, 11, 20) }),
            Is.EqualTo(new DateRow(new DateOnly(2026, 11, 20))));
    }

    private sealed record DateRow(DateOnly Day);
    //#endif

    private async Task AssertListsAsync()
    {
        await using var connection = Connect();
        var tables = await TablesAsync(connection);
        // Names are ordered by character code: upper case, lower case, kanji.
        Assert.That(
            (await connection.ListClassRoomsAsync(tables["classrooms"], 10, 0, default))
                .Select(room => (room.Name, room.MaxStudents, room.EnrolledCount, room.RemainingCapacity, room.IsFull)),
            Is.EqualTo(new[] { ("Art", 5, 1, 4, false), ("数学 A", 2, 1, 1, false) }));

        var students = await connection.ListStudentsAsync(tables["students"], tables["enrollments"], 10, 0, default);
        Assert.That(students.Select(student => (student.Name, student.MaxClassCount)),
            Is.EqualTo(new[] { ("Bob", 1), ("Bob", 1), ("alice", 3), ("山田 花子", 1) }));
        Assert.That(students.Select(student => student.EnrolledClassRoomIds),
            Is.EqualTo(new List<Guid>[] { [], [], [Art], [Math] }));

        Assert.That(
            (await connection.ListEnrollmentsAsync(tables["enrollments"], null, null, default)).Select(row => (row.StudentId, row.ClassRoomId)),
            Is.EqualTo(new[] { (Alice, Art), (Hanako, Math) }));
        Assert.That(
            (await connection.ListEnrollmentsAsync(tables["enrollments"], Math, Hanako, default)).Single().StudentId, Is.EqualTo(Hanako));
        Assert.That(await connection.ListEnrollmentsAsync(tables["enrollments"], Math, Alice, default), Is.Empty);
    }

    private async Task<int> CatchUpAsync()
    {
        var total = 0;
        for (int applied; (applied = (await _executor.CatchUpOnceAsync(_view)).AppliedEvents) > 0;)
        {
            total += applied;
        }

        return total;
    }

    private static async Task<Dictionary<string, string>> TablesAsync(DbConnection connection) =>
        (await connection.QueryAsync<(string Logical, string Physical)>(
            "SELECT logical_table, physical_table FROM sekiban_mv_registry;")).ToDictionary(t => t.Logical, t => t.Physical);

    private static Event ToEvent(IEventPayload payload, DateTime time) => new(
        payload,
        SortableUniqueId.Generate(time, Guid.CreateVersion7()),
        payload.GetType().Name,
        Guid.CreateVersion7(),
        new EventMetadata("test", "test", "test"),
        []);

    //#if (sqlserver)
    private string ConnectionString =>
        new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = "Views", Pooling = false }.ConnectionString;

    private DbConnection Connect() => new SqlConnection(ConnectionString);
    //#else
    private string ConnectionString =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Pooling = false }.ConnectionString;

    private DbConnection Connect() => new NpgsqlConnection(ConnectionString);
    //#endif
}
