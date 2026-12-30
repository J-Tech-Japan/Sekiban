using Dcb.EventSource;
using Dcb.EventSource.MeetingRoom.ApprovalRequest;
using Dcb.EventSource.MeetingRoom.Reservation;
using Dcb.EventSource.MeetingRoom.Room;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.ApprovalRequest;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.States.ApprovalRequest.Deciders;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.Tags;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
using System.Text.Json;

namespace SekibanDcbDecider.Unit;

/// <summary>
///     The complete state tables of reservations and approval requests.
///     Each test runs every cell, and fails when a state, event or command has no row or column.
/// </summary>
public class ReservationStateMachineTests
{
    // "-" : the event is ignored and the state stays the same.
    private const string ReservationEvents = """
        State                | DraftCreated | HoldCommitted | Confirmed | Cancelled | Rejected
        Empty                | Draft        | -             | -         | -         | -
        Draft                | -            | Held          | -         | Cancelled | -
        Held                 | -            | -             | Confirmed | Cancelled | -
        HeldAwaitingApproval | -            | -             | Confirmed | Cancelled | Rejected
        Confirmed            | -            | -             | -         | Cancelled | -
        Cancelled            | -            | -             | -         | -         | -
        Rejected             | -            | -             | -         | -         | -
        """;

    private const string ApprovalEvents = """
        State     | FlowStarted | DecisionRecorded:Approved | DecisionRecorded:Rejected | RequestWithdrawn
        Empty     | Pending     | -                         | -                         | -
        Pending   | -           | Approved                  | Rejected                  | Withdrawn
        Approved  | -           | -                         | -                         | -
        Rejected  | -           | -                         | -                         | -
        Withdrawn | -           | -                         | -                         | -
        """;

    // "x" : the command is rejected and nothing is written.
    private const string ReservationCommands = """
        State                | CreateReservationDraft | CreateQuickReservation | CommitReservationHold | ConfirmReservation | CancelReservation | RejectReservation | RecordApprovalDecision:Approved | RecordApprovalDecision:Rejected
        Empty                | Draft                  | Confirmed              | x                     | x                  | x                 | x                 | x                               | x
        Draft                | x                      | x                      | Held                  | x                  | Cancelled         | x                 | x                               | x
        Held                 | x                      | x                      | x                     | Confirmed          | Cancelled         | x                 | x                               | x
        HeldAwaitingApproval | x                      | x                      | x                     | x                  | Cancelled         | Rejected          | Confirmed                       | Rejected
        Confirmed            | x                      | x                      | x                     | x                  | Cancelled         | x                 | x                               | x
        Cancelled            | x                      | x                      | x                     | x                  | x                 | x                 | x                               | x
        Rejected             | x                      | x                      | x                     | x                  | x                 | x                 | x                               | x
        """;

    private static readonly DateTime Start = NextMonthAt(9);
    private static readonly Guid ReservationId = Guid.CreateVersion7();
    private static readonly Guid ApprovalId = Guid.CreateVersion7();
    private static readonly Guid RoomId = Guid.CreateVersion7();
    private static readonly Guid UserId = Guid.CreateVersion7();

    private static readonly IReadOnlyDictionary<string, ReservationState> ReservationStates =
        new Dictionary<string, ReservationState>
        {
            ["Empty"] = new ReservationState.ReservationEmpty(),
            ["Draft"] = new ReservationState.ReservationDraft(),
            ["Held"] = new ReservationState.ReservationHeld(),
            ["HeldAwaitingApproval"] = new ReservationState.ReservationHeld
                { RequiresApproval = true, ApprovalRequestId = ApprovalId },
            ["Confirmed"] = new ReservationState.ReservationConfirmed(),
            ["Cancelled"] = new ReservationState.ReservationCancelled(),
            ["Rejected"] = new ReservationState.ReservationRejected()
        };

    private static readonly IReadOnlyDictionary<string, IEventPayload> ReservationEventSamples =
        new Dictionary<string, IEventPayload>
        {
            ["DraftCreated"] = new ReservationDraftCreated(
                ReservationId, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync"),
            ["HoldCommitted"] = new ReservationHoldCommitted(
                ReservationId, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync", false, null, null),
            ["Confirmed"] = new ReservationConfirmed(
                ReservationId, RoomId, UserId, Start, Start.AddHours(1), "Sync", Start, null),
            ["Cancelled"] = new ReservationCancelled(
                ReservationId, RoomId, Start, Start.AddHours(1), "No longer needed", Start),
            ["Rejected"] = new ReservationRejected(ReservationId, RoomId, ApprovalId, "Not available", Start)
        };

    private static readonly IReadOnlyDictionary<string, ApprovalRequestState> ApprovalStates =
        new Dictionary<string, ApprovalRequestState>
        {
            ["Empty"] = new ApprovalRequestState.ApprovalRequestEmpty(),
            ["Pending"] = new ApprovalRequestState.ApprovalRequestPending(),
            ["Approved"] = new ApprovalRequestState.ApprovalRequestApproved(),
            ["Rejected"] = new ApprovalRequestState.ApprovalRequestRejected(),
            ["Withdrawn"] = new ApprovalRequestState.ApprovalRequestWithdrawn()
        };

    private static readonly IReadOnlyDictionary<string, IEventPayload> ApprovalEventSamples =
        new Dictionary<string, IEventPayload>
        {
            ["FlowStarted"] = new ApprovalFlowStarted(ApprovalId, ReservationId, RoomId, UserId, [], Start, null),
            ["DecisionRecorded:Approved"] = new ApprovalDecisionRecorded(
                ApprovalId, ReservationId, UserId, ApprovalDecision.Approved, null, Start),
            ["DecisionRecorded:Rejected"] = new ApprovalDecisionRecorded(
                ApprovalId, ReservationId, UserId, ApprovalDecision.Rejected, null, Start),
            ["RequestWithdrawn"] = new ApprovalRequestWithdrawn(ApprovalId, ReservationId, "No longer needed", Start)
        };

    private static readonly IReadOnlyDictionary<string, Func<ISekibanExecutor, Guid, Task>> Commands =
        new Dictionary<string, Func<ISekibanExecutor, Guid, Task>>
        {
            [nameof(CreateReservationDraft)] = (executor, _) => executor.ExecuteAsync(new CreateReservationDraft
            {
                ReservationId = ReservationId, RoomId = RoomId, OrganizerId = UserId, OrganizerName = "Alice",
                StartTime = Start, EndTime = Start.AddHours(1), Purpose = "Sync"
            }),
            [nameof(CreateQuickReservation)] = (executor, _) => executor.ExecuteAsync(QuickReservation(RoomId, null)),
            [nameof(CommitReservationHold)] = (executor, _) => executor.ExecuteAsync(new CommitReservationHold
                { ReservationId = ReservationId, RequestedByUserId = UserId }),
            [nameof(ConfirmReservation)] = (executor, _) => executor.ExecuteAsync(new ConfirmReservation
                { ReservationId = ReservationId, RoomId = RoomId }),
            [nameof(CancelReservation)] = (executor, _) => executor.ExecuteAsync(new CancelReservation
                { ReservationId = ReservationId, Reason = "No longer needed", RequestedByUserId = UserId }),
            [nameof(RejectReservation)] = (executor, approvalId) => executor.ExecuteAsync(new RejectReservation
            {
                ReservationId = ReservationId, ApprovalRequestId = approvalId, Reason = "Not available",
                RejectedByUserId = UserId
            }),
            [$"{nameof(RecordApprovalDecision)}:Approved"] = (executor, approvalId) =>
                executor.ExecuteAsync(Decision(approvalId, ApprovalDecision.Approved)),
            [$"{nameof(RecordApprovalDecision)}:Rejected"] = (executor, approvalId) =>
                executor.ExecuteAsync(Decision(approvalId, ApprovalDecision.Rejected))
        };

    [Test]
    public void EveryReservationEventInEveryState() => AssertEventTable(
        ReservationEvents, ReservationStates, ReservationEventSamples, ReservationProjector.Project, NameOf);

    [Test]
    public void EveryApprovalEventInEveryState() => AssertEventTable(
        ApprovalEvents, ApprovalStates, ApprovalEventSamples, ApprovalRequestProjector.Project, NameOf);

    [TestCaseSource(nameof(CommandCells))]
    public async Task EveryReservationCommandInEveryState(string state, string command, string expected)
    {
        var domain = DomainType.GetDomainTypes();
        var store = new InMemoryEventStore(domain.EventTypes);
        ISekibanExecutor executor = new InMemoryDcbExecutorForTesting(domain, store);
        await BringToAsync(executor, state);
        Assert.That(NameOf(await StateAsync(executor)), Is.EqualTo(state), "arranged state");

        // Give every state a pending request, so that a refused decision is refused because of the reservation.
        var approvalId = ApprovalId;
        if (state != "HeldAwaitingApproval" && IsDecision(command))
        {
            approvalId = Guid.CreateVersion7();
            await executor.ExecuteAsync(new SeedApproval(approvalId));
        }

        var before = await store.GetEventCountAsync();
        if (expected == "x")
        {
            Assert.ThrowsAsync<CommandRejectedException>(() => Commands[command](executor, approvalId));
            Assert.That(await store.GetEventCountAsync(), Is.EqualTo(before), "a rejected command writes nothing");
            Assert.That(NameOf(await StateAsync(executor)), Is.EqualTo(state));
        }
        else
        {
            await Commands[command](executor, approvalId);
            Assert.That(NameOf(await StateAsync(executor)), Is.EqualTo(expected));
        }
    }

    [Test]
    public void TablesCoverEveryStateEventAndCommand()
    {
        AssertCovers(typeof(ReservationState).GetNestedTypes(), ReservationStates.Values);
        AssertCovers(typeof(ApprovalRequestState).GetNestedTypes(), ApprovalStates.Values);
        AssertCovers(EventTypesNextTo(typeof(ReservationDraftCreated)), ReservationEventSamples.Values);
        AssertCovers(EventTypesNextTo(typeof(ApprovalFlowStarted)), ApprovalEventSamples.Values);

        var commandTypes = typeof(CreateReservationDraft).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(CreateReservationDraft).Namespace
                || type.Namespace == typeof(RecordApprovalDecision).Namespace)
            .Where(type => type.GetInterfaces().Any(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(ICommandWithHandler<>)))
            .Select(type => type.Name);
        Assert.That(Commands.Keys.Select(name => name.Split(':')[0]).Distinct(), Is.EquivalentTo(commandTypes));

        AssertAxes(ReservationEvents, ReservationStates.Keys, ReservationEventSamples.Keys);
        AssertAxes(ApprovalEvents, ApprovalStates.Keys, ApprovalEventSamples.Keys);
        AssertAxes(ReservationCommands, ReservationStates.Keys, Commands.Keys);
    }

    [Test]
    public void EveryStateSurvivesJson()
    {
        var options = DomainType.GetDomainTypes().JsonSerializerOptions;
        foreach (ITagStatePayload state in ReservationStates.Values.Concat<ITagStatePayload>(ApprovalStates.Values))
        {
            var json = JsonSerializer.Serialize(state, state.GetType(), options);
            var restored = JsonSerializer.Deserialize(json, state.GetType(), options);
            Assert.That(JsonSerializer.Serialize(restored, state.GetType(), options), Is.EqualTo(json));
        }
    }

    private static IEnumerable<TestCaseData> CommandCells() =>
        Cells(ReservationCommands).Select(cell => new TestCaseData(cell.State, cell.Column, cell.Expected));

    private static async Task BringToAsync(ISekibanExecutor executor, string state)
    {
        var approvalRoomId = Guid.CreateVersion7();
        await executor.ExecuteAsync(new CreateRoom { RoomId = RoomId, Name = "Open room", Location = "1F", Capacity = 4 });
        await executor.ExecuteAsync(new CreateRoom
            { RoomId = approvalRoomId, Name = "Board room", Location = "2F", Capacity = 9, RequiresApproval = true });
        if (state is "HeldAwaitingApproval" or "Rejected")
        {
            await executor.ExecuteAsync(QuickReservation(approvalRoomId, ApprovalId));
        }

        string[] commands = state switch
        {
            "Empty" or "HeldAwaitingApproval" => [],
            "Draft" => [nameof(CreateReservationDraft)],
            "Held" => [nameof(CreateReservationDraft), nameof(CommitReservationHold)],
            "Confirmed" => [nameof(CreateQuickReservation)],
            "Cancelled" => [nameof(CreateReservationDraft), nameof(CancelReservation)],
            "Rejected" => [nameof(RejectReservation)],
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No way to reach this state is defined")
        };
        foreach (var command in commands)
        {
            await Commands[command](executor, ApprovalId);
        }
    }

    private static CreateQuickReservation QuickReservation(Guid roomId, Guid? approvalId) => new()
    {
        ReservationId = ReservationId, RoomId = roomId, OrganizerId = UserId, OrganizerName = "Alice",
        StartTime = Start, EndTime = Start.AddHours(1), Purpose = "Sync", ApprovalRequestId = approvalId
    };

    private static RecordApprovalDecision Decision(Guid approvalId, ApprovalDecision decision) => new()
        { ApprovalRequestId = approvalId, ReservationId = ReservationId, ApproverId = UserId, Decision = decision };

    private static bool IsDecision(string command) =>
        command.StartsWith(nameof(RecordApprovalDecision), StringComparison.Ordinal) || command == nameof(RejectReservation);

    private static async Task<ITagStatePayload> StateAsync(ISekibanExecutor executor) =>
        (await executor.GetTagStateAsync(
            new TagStateId(new ReservationTag(ReservationId), nameof(ReservationProjector)))).Payload;

    private static string NameOf(ITagStatePayload state) => state switch
    {
        EmptyTagStatePayload => "Empty",
        ReservationState.ReservationHeld { RequiresApproval: true } => "HeldAwaitingApproval",
        ReservationState => state.GetType().Name["Reservation".Length..],
        ApprovalRequestState => state.GetType().Name["ApprovalRequest".Length..],
        _ => state.GetType().Name
    };

    private static void AssertEventTable<TState>(
        string table,
        IReadOnlyDictionary<string, TState> states,
        IReadOnlyDictionary<string, IEventPayload> events,
        Func<ITagStatePayload, Event, ITagStatePayload> project,
        Func<ITagStatePayload, string> nameOf) where TState : ITagStatePayload
    {
        Assert.Multiple(() =>
        {
            foreach (var (state, column, expected) in Cells(table))
            {
                var next = project(states[state], Wrap(events[column]));
                if (expected == "-")
                {
                    Assert.That(next, Is.SameAs(states[state]), $"{state} ignores {column}");
                }
                else
                {
                    Assert.That(nameOf(next), Is.EqualTo(expected), $"{state} + {column}");
                }
            }
        });
    }

    private static Event Wrap(IEventPayload payload) =>
        new(payload, SortableUniqueId.GenerateNew(), payload.GetType().Name, Guid.CreateVersion7(),
            new EventMetadata("test", "test", "test"), []);

    private static IEnumerable<Type> EventTypesNextTo(Type sample) =>
        sample.Assembly.GetTypes().Where(type => type.Namespace == sample.Namespace
            && type.IsAssignableTo(typeof(IEventPayload)));

    private static void AssertCovers(IEnumerable<Type> types, IEnumerable<object> samples) =>
        Assert.That(samples.Select(sample => sample.GetType()).Distinct(), Is.EquivalentTo(types));

    private static void AssertAxes(string table, IEnumerable<string> states, IEnumerable<string> columns)
    {
        var cells = Cells(table).ToList();
        Assert.That(cells.Select(cell => cell.State).Distinct(), Is.EquivalentTo(states));
        Assert.That(cells.Select(cell => cell.Column).Distinct(), Is.EquivalentTo(columns));
    }

    private static IEnumerable<(string State, string Column, string Expected)> Cells(string table)
    {
        var rows = table.Split('\n').Select(line => line.Split('|', StringSplitOptions.TrimEntries)).ToList();
        return rows.Skip(1).SelectMany(row => rows[0].Skip(1).Select((column, i) => (row[0], column, row[i + 1])));
    }

    private static DateTime NextMonthAt(int hour)
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, 1, hour, 0, 0, DateTimeKind.Utc).AddMonths(1).AddDays(2);
    }

    /// <summary>Starts an approval request, which no sample command does on its own.</summary>
    private sealed record SeedApproval(Guid ApprovalRequestId) : ICommandWithHandler<SeedApproval>
    {
        public static Task<EventOrNone> HandleAsync(SeedApproval command, ICommandContext context) =>
            Task.FromResult<EventOrNone>(new ApprovalRequestState.ApprovalRequestEmpty().Start(
                command.ApprovalRequestId, ReservationId, RoomId, UserId, [], DateTime.UtcNow, null).GetEventWithTags());
    }
}
