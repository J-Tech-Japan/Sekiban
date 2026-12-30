using Dcb.EventSource;
using Dcb.EventSource.MeetingRoom.Room;
using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.Tags;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
using System.Text.Json;
using static SekibanDcbDeciderAws.Unit.TransitionTable;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>
///     Runs every user entry of <c>formal/transitions.json</c> through the real handlers and projectors.
/// </summary>
public class UserStateMachineTests
{
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly DateTime Now = DateTime.UtcNow;

    private static readonly UserDirectoryState[] States =
    [
        new UserDirectoryState.UserDirectoryEmpty(),
        new UserDirectoryState.UserDirectoryActive(),
        new UserDirectoryState.UserDirectoryDeactivated()
    ];

    private static readonly IEventPayload[] Events =
    [
        new UserRegistered(UserId, "Alice", "alice@example.com", null, Now),
        new UserProfileUpdated(UserId, "Alice", "alice@example.com", null, 7),
        new UserDeactivated(UserId, null, Now),
        new UserReactivated(UserId, Now)
    ];

    private static readonly IReadOnlyDictionary<string, Func<ISekibanExecutor, Task>> Commands =
        new Dictionary<string, Func<ISekibanExecutor, Task>>
        {
            [nameof(RegisterUser)] = executor => executor.ExecuteAsync(new RegisterUser
                { UserId = UserId, DisplayName = "Alice", Email = "alice@example.com" }),
            [nameof(UpdateUserMonthlyReservationLimit)] = executor => executor.ExecuteAsync(
                new UpdateUserMonthlyReservationLimit { UserId = UserId, MonthlyReservationLimit = 7 }),
            [nameof(DeactivateUser)] = executor => executor.ExecuteAsync(new DeactivateUser { UserId = UserId }),
            [nameof(ReactivateUser)] = executor => executor.ExecuteAsync(new ReactivateUser { UserId = UserId })
        };

    [Test]
    public void EveryUserEventInEveryState() => AssertEvents(
        "userEvents", States, Events, NameOf, ev => ev.GetType().Name, UserDirectoryProjector.Project);

    [TestCaseSource(nameof(CommandCells))]
    public async Task EveryUserCommandInEveryState(string state, string command)
    {
        var entry = Root.GetProperty("userCommands").GetProperty(state);
        var expected = entry.GetProperty("results").GetProperty(command);
        var (store, executor) = Create();
        foreach (var step in entry.GetProperty("path").EnumerateArray())
        {
            await Commands[step.GetString()!](executor);
        }
        Assert.That(await StateNameAsync(executor), Is.EqualTo(state), "arranged state");

        var before = (await store.ReadAllEventsAsync()).Count();
        if (expected.ValueKind == JsonValueKind.Null)
        {
            Assert.ThrowsAsync<CommandRejectedException>(() => Commands[command](executor));
            Assert.That((await store.ReadAllEventsAsync()).Count(), Is.EqualTo(before), "a rejected command writes nothing");
            return;
        }

        await Commands[command](executor);
        Assert.That(
            (await store.ReadAllEventsAsync()).Skip(before).Select(ev => ev.Payload.GetType().Name),
            Is.EqualTo(expected.GetProperty("events").EnumerateArray().Select(ev => ev.GetString())));
        Assert.That(await StateNameAsync(executor), Is.EqualTo(expected.GetProperty("next").GetString()));
    }

    [Test]
    public void TableCoversEveryStateEventAndCommand()
    {
        AssertCovers(typeof(UserDirectoryState).GetNestedTypes(), States);
        AssertCovers(EventTypesNextTo(typeof(UserRegistered)), Events);

        var commandTypes = typeof(RegisterUser).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(RegisterUser).Namespace && type.IsAssignableTo(typeof(ICommand)))
            .Select(type => type.Name);
        Assert.That(Commands.Keys, Is.EquivalentTo(commandTypes));
        foreach (var state in Root.GetProperty("userCommands").EnumerateObject())
        {
            Assert.That(NamesIn(state.Value.GetProperty("results")), Is.EquivalentTo(Commands.Keys), state.Name);
        }
    }

    [Test]
    public void EveryStateSurvivesJson() => AssertSurvivesJson(
        States, DomainType.GetDomainTypes().JsonSerializerOptions);

    [Test]
    public async Task ReactivatingKeepsTheProfile()
    {
        var (_, executor) = Create();
        await executor.ExecuteAsync(new RegisterUser
        {
            UserId = UserId, DisplayName = "Alice", Email = "alice@example.com", Department = "Sales",
            MonthlyReservationLimit = 9, IsAdmin = true
        });
        var user = await UserAsync(executor);

        await executor.ExecuteAsync(new DeactivateUser { UserId = UserId, Reason = "Wrong person" });
        Assert.That(((UserDirectoryState.UserDirectoryDeactivated)await UserAsync(executor)).DeactivationReason,
            Is.EqualTo("Wrong person"));
        await executor.ExecuteAsync(new ReactivateUser { UserId = UserId });

        Assert.That(await UserAsync(executor), Is.EqualTo(user));
    }

    /// <summary>
    ///     An event that no command writes is unused code, or a forgotten command. The tables list what the
    ///     commands write, and the tests above confirm it. The rooms have no table, so their commands run here.
    /// </summary>
    [Test]
    public async Task EveryEventIsWrittenByACommand()
    {
        var (store, executor) = Create();
        var roomId = Guid.CreateVersion7();
        await executor.ExecuteAsync(new CreateRoom { RoomId = roomId, Name = "Room", Location = "1F", Capacity = 4 });
        await executor.ExecuteAsync(new UpdateRoom { RoomId = roomId, Name = "Board", Location = "1F", Capacity = 4 });
        await executor.ExecuteAsync(new DeactivateRoom { RoomId = roomId });
        await executor.ExecuteAsync(new ReactivateRoom { RoomId = roomId });
        var written = (await store.ReadAllEventsAsync()).Select(ev => ev.Payload.GetType().Name)
            .Concat(from section in new[] { "commands", "userCommands" }
                from state in Root.GetProperty(section).EnumerateObject()
                from result in state.Value.GetProperty("results").EnumerateObject()
                where result.Value.ValueKind != JsonValueKind.Null
                from ev in result.Value.GetProperty("events").EnumerateArray()
                select ev.GetString()!.Split(':')[0]);

        var declared = typeof(MeetingRoomModelTypes).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false } && type.IsAssignableTo(typeof(IEventPayload)))
            .Select(type => type.Name);
        Assert.That(written.Distinct(), Is.EquivalentTo(declared));
    }

    private static IEnumerable<TestCaseData> CommandCells() => TransitionTable.CommandCells("userCommands");

    private static (InMemoryEventStore Store, ISekibanExecutor Executor) Create()
    {
        var domain = DomainType.GetDomainTypes();
        var store = new InMemoryEventStore(domain.EventTypes);
        return (store, new InMemoryDcbExecutorForTesting(domain, store));
    }

    // The names that the Lean model uses

    private static string NameOf(ITagStatePayload state) => state switch
    {
        EmptyTagStatePayload => "Empty",
        UserDirectoryState => state.GetType().Name["UserDirectory".Length..],
        _ => state.GetType().Name
    };

    private static async Task<string> StateNameAsync(ISekibanExecutor executor) =>
        NameOf(await UserAsync(executor));

    private static async Task<ITagStatePayload> UserAsync(ISekibanExecutor executor) =>
        (await executor.GetTagStateAsync(new TagStateId(new UserTag(UserId), nameof(UserDirectoryProjector)))).Payload;
}
