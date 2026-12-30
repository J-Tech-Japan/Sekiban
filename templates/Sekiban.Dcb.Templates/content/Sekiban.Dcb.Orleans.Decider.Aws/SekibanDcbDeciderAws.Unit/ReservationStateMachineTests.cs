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
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
using System.Text.Json;
using static SekibanDcbDeciderAws.Unit.TransitionTable;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>
///     Runs every reservation entry of <c>formal/transitions.json</c> through the real handlers and projectors.
///     The table is generated from the Lean model, which proves that it is complete and has no dead ends.
///     A state, event or command that exists only on one side fails a test.
/// </summary>
public class ReservationStateMachineTests
{
    private const string ApprovalRoom = ":ApprovalRoom";

    private static readonly DateTime Start = NextMonthAt(9);
    private static readonly string[] Times = ["NotStarted", "Started", "Over"];
    private static readonly Guid ReservationId = Guid.CreateVersion7();
    private static readonly Guid ApprovalId = Guid.CreateVersion7();
    private static readonly Guid RoomId = Guid.CreateVersion7();
    private static readonly Guid UserId = Guid.CreateVersion7();

    private static readonly ReservationState[] ReservationStates =
    [
        new ReservationState.ReservationEmpty(),
        new ReservationState.ReservationDraft(),
        new ReservationState.ReservationHeld(),
        new ReservationState.ReservationHeld { RequiresApproval = true, ApprovalRequestId = ApprovalId },
        new ReservationState.ReservationConfirmed(),
        new ReservationState.ReservationCancelled(),
        new ReservationState.ReservationRejected()
    ];

    private static readonly ApprovalRequestState[] ApprovalStates =
    [
        new ApprovalRequestState.ApprovalRequestEmpty(),
        new ApprovalRequestState.ApprovalRequestPending(),
        new ApprovalRequestState.ApprovalRequestApproved(),
        new ApprovalRequestState.ApprovalRequestRejected(),
        new ApprovalRequestState.ApprovalRequestWithdrawn()
    ];

    private static readonly IEventPayload[] Events =
    [
        new ReservationDraftCreated(ReservationId, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync"),
        Hold(requiresApproval: false),
        Hold(requiresApproval: true),
        new ReservationConfirmed(ReservationId, RoomId, UserId, Start, Start.AddHours(1), "Sync", Start, null),
        new ReservationCancelled(ReservationId, RoomId, Start, Start.AddHours(1), "No longer needed", Start),
        new ReservationRejected(ReservationId, RoomId, ApprovalId, "Not available", Start),
        new ReservationRescheduled(ReservationId, RoomId, UserId, Start, Start.AddHours(1), Start.AddHours(2),
            Start.AddHours(3), "Sync", Start),
        new ApprovalFlowStarted(ApprovalId, ReservationId, RoomId, UserId, [], Start, null),
        new ApprovalDecisionRecorded(ApprovalId, ReservationId, UserId, ApprovalDecision.Approved, null, Start),
        new ApprovalDecisionRecorded(ApprovalId, ReservationId, UserId, ApprovalDecision.Rejected, null, Start),
        new ApprovalRequestWithdrawn(ApprovalId, ReservationId, "No longer needed", Start)
    ];

    private static readonly IReadOnlyDictionary<string, Func<ISekibanExecutor, Guid, Task>> Commands =
        new Dictionary<string, Func<ISekibanExecutor, Guid, Task>>
        {
            [nameof(CreateReservationDraft)] = (executor, _) => executor.ExecuteAsync(new CreateReservationDraft
            {
                ReservationId = ReservationId, RoomId = RoomId, OrganizerId = UserId, OrganizerName = "Alice",
                StartTime = Start, EndTime = Start.AddHours(1), Purpose = "Sync"
            }),
            [nameof(CreateQuickReservation)] = QuickReserveAsync,
            [nameof(CreateQuickReservation) + ApprovalRoom] = QuickReserveAsync,
            [nameof(CommitReservationHold)] = HoldAsync,
            [nameof(CommitReservationHold) + ApprovalRoom] = HoldAsync,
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
                DecideAsync(executor, approvalId, ApprovalDecision.Approved),
            [$"{nameof(RecordApprovalDecision)}:Rejected"] = (executor, approvalId) =>
                DecideAsync(executor, approvalId, ApprovalDecision.Rejected),
            [nameof(RescheduleReservation)] = async (executor, _) =>
            {
                // Close to the current time, so that the rule about the month is not the reason for a rejection
                var start = (await ReservationAsync(executor) as ReservationState.ReservationConfirmed)?.StartTime ?? Start;
                start = (start > DateTime.UtcNow ? start : DateTime.UtcNow).AddHours(2);
                await executor.ExecuteAsync(new RescheduleReservation
                {
                    ReservationId = ReservationId, StartTime = start, EndTime = start.AddHours(1), RequestedByUserId = UserId
                });
            }
        };

    [Test]
    public void EveryReservationEventInEveryState() =>
        AssertEvents("reservationEvents", ReservationStates, Events, NameOf, NameOf, ReservationProjector.Project);

    [Test]
    public void EveryApprovalEventInEveryState() =>
        AssertEvents("approvalEvents", ApprovalStates, Events, NameOf, NameOf, ApprovalRequestProjector.Project);

    [TestCaseSource(nameof(CommandCells))]
    public async Task EveryReservationCommandInEveryState(string state, string command)
    {
        var entry = Root.GetProperty("commands").GetProperty(state);
        var path = entry.GetProperty("path").EnumerateArray().Select(step => step.GetString()!).ToList();
        var expected = entry.GetProperty("results").GetProperty(command);

        var domain = DomainType.GetDomainTypes();
        var store = new InMemoryEventStore(domain.EventTypes);
        ISekibanExecutor executor = new InMemoryDcbExecutorForTesting(domain, store);
        await executor.ExecuteAsync(new CreateRoom { RoomId = RoomId, Name = "Room", Location = "1F", Capacity = 4 });
        foreach (var step in path)
        {
            await SetRoomForAsync(executor, step);
            await Commands[step](executor, await ApprovalIdAsync(store));
        }
        // The handlers accept only future times. Let time pass by storing the same events with earlier times.
        if (entry.GetProperty("time").GetString() is not "NotStarted" and var time)
        {
            var start = DateTime.UtcNow.AddMinutes(time == "Started" ? -30 : -90);
            var moved = (await store.ReadAllEventsAsync()).Select(ev => ev with { Payload = MoveTo(start, ev.Payload) }).ToList();
            store = new InMemoryEventStore(domain.EventTypes);
            executor = new InMemoryDcbExecutorForTesting(domain, store);
            await store.WriteEventsAsync(moved);
        }
        Assert.That(await StateNameAsync(executor, store), Is.EqualTo(state), "arranged state");

        // Without a pending request, a decision is refused twice: first because the request is not pending, and
        // then, with a pending request of its own, because of the reservation.
        var approvalId = await ApprovalIdAsync(store);
        if (!state.Contains("/Pending/", StringComparison.Ordinal))
        {
            var existingId = approvalId;
            approvalId = Guid.CreateVersion7();
            if (command.StartsWith(nameof(RecordApprovalDecision), StringComparison.Ordinal)
                || command == nameof(RejectReservation))
            {
                var count = (await store.ReadAllEventsAsync()).Count();
                Assert.ThrowsAsync<CommandRejectedException>(() => Commands[command](executor, existingId));
                Assert.That((await store.ReadAllEventsAsync()).Count(), Is.EqualTo(count), "a refused decision writes nothing");
                await executor.ExecuteAsync(new SeedApproval(approvalId));
            }
        }

        await SetRoomForAsync(executor, command);
        var before = (await store.ReadAllEventsAsync()).Count();
        if (expected.ValueKind == JsonValueKind.Null)
        {
            Assert.ThrowsAsync<CommandRejectedException>(() => Commands[command](executor, approvalId));
            Assert.That((await store.ReadAllEventsAsync()).Count(), Is.EqualTo(before), "a rejected command writes nothing");
            return;
        }

        await Commands[command](executor, approvalId);
        Assert.That(
            (await store.ReadAllEventsAsync()).Skip(before).Select(ev => NameOf(ev.Payload)),
            Is.EqualTo(expected.GetProperty("events").EnumerateArray().Select(ev => ev.GetString())));
        Assert.That(await StateNameAsync(executor, store), Is.EqualTo(expected.GetProperty("next").GetString()));
    }

    [Test]
    public void TableCoversEveryStateEventAndCommand()
    {
        AssertCovers(typeof(ReservationState).GetNestedTypes(), ReservationStates);
        AssertCovers(typeof(ApprovalRequestState).GetNestedTypes(), ApprovalStates);
        AssertCovers(
            EventTypesNextTo(typeof(ReservationDraftCreated)).Concat(EventTypesNextTo(typeof(ApprovalFlowStarted))),
            Events);

        var commandTypes = typeof(CreateReservationDraft).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(CreateReservationDraft).Namespace
                || type.Namespace == typeof(RecordApprovalDecision).Namespace)
            .Where(type => type.GetInterfaces().Any(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(ICommandWithHandler<>)))
            .Select(type => type.Name);
        Assert.That(Commands.Keys.Select(name => name.Split(':')[0]).Distinct(), Is.EquivalentTo(commandTypes));
        // Every state occurs at every time. Only a reservation that does not exist has no time.
        foreach (var state in NamesIn(Root.GetProperty("commands")).GroupBy(name => name[..name.LastIndexOf('/')]))
        {
            var times = state.Select(name => name.Split('/')[2]);
            Assert.That(times, Is.EquivalentTo(state.Key == "Empty/Empty" ? Times[..1] : Times), state.Key);
        }
        foreach (var state in Root.GetProperty("commands").EnumerateObject())
        {
            Assert.That(NamesIn(state.Value.GetProperty("results")), Is.EquivalentTo(Commands.Keys), state.Name);
        }
    }

    [Test]
    public void EveryStateSurvivesJson() => AssertSurvivesJson(
        ReservationStates.Concat<ITagStatePayload>(ApprovalStates), DomainType.GetDomainTypes().JsonSerializerOptions);

    private static IEnumerable<TestCaseData> CommandCells() => TransitionTable.CommandCells("commands");

    // The names that the Lean model uses

    private static string NameOf(ITagStatePayload state) => state switch
    {
        EmptyTagStatePayload => "Empty",
        ReservationState.ReservationHeld { RequiresApproval: true } => "HeldAwaitingApproval",
        ReservationState => state.GetType().Name["Reservation".Length..],
        ApprovalRequestState => state.GetType().Name["ApprovalRequest".Length..],
        _ => state.GetType().Name
    };

    private static string NameOf(IEventPayload payload) => payload switch
    {
        ReservationHoldCommitted { RequiresApproval: true } => $"{nameof(ReservationHoldCommitted)}:RequiresApproval",
        ApprovalDecisionRecorded recorded => $"{nameof(ApprovalDecisionRecorded)}:{recorded.Decision}",
        _ => payload.GetType().Name
    };

    private static async Task<string> StateNameAsync(ISekibanExecutor executor, InMemoryEventStore store)
    {
        var reservation = await ReservationAsync(executor);
        return $"{NameOf(reservation)}/{NameOf(await ApprovalAsync(executor, store))}/{TimeOf(reservation)}";
    }

    private static string TimeOf(ITagStatePayload state)
    {
        var (start, end) = state switch
        {
            ReservationState.ReservationDraft draft => (draft.StartTime, draft.EndTime),
            ReservationState.ReservationHeld held => (held.StartTime, held.EndTime),
            ReservationState.ReservationConfirmed confirmed => (confirmed.StartTime, confirmed.EndTime),
            ReservationState.ReservationCancelled cancelled => (cancelled.StartTime, cancelled.EndTime),
            ReservationState.ReservationRejected rejected => (rejected.StartTime, rejected.EndTime),
            _ => (DateTime.MaxValue, DateTime.MaxValue)
        };
        var now = DateTime.UtcNow;
        return now < start ? "NotStarted" : now < end ? "Started" : "Over";
    }

    private static IEventPayload MoveTo(DateTime start, IEventPayload payload) => payload switch
    {
        ReservationDraftCreated created => created with { StartTime = start, EndTime = start.AddHours(1) },
        ReservationHoldCommitted committed => committed with { StartTime = start, EndTime = start.AddHours(1) },
        ReservationConfirmed confirmed => confirmed with { StartTime = start, EndTime = start.AddHours(1) },
        ReservationCancelled cancelled => cancelled with { StartTime = start, EndTime = start.AddHours(1) },
        _ => payload
    };

    private static async Task<ITagStatePayload> ReservationAsync(ISekibanExecutor executor) =>
        (await executor.GetTagStateAsync(
            new TagStateId(new ReservationTag(ReservationId), nameof(ReservationProjector)))).Payload;

    private static async Task<ITagStatePayload> ApprovalAsync(ISekibanExecutor executor, InMemoryEventStore store) =>
        (await executor.GetTagStateAsync(new TagStateId(
            new ApprovalRequestTag(await ApprovalIdAsync(store)), nameof(ApprovalRequestProjector)))).Payload;

    // CommitReservationHold chooses the request ID itself, so read it from the event.
    private static async Task<Guid> ApprovalIdAsync(InMemoryEventStore store) =>
        (await store.ReadAllEventsAsync()).Select(ev => ev.Payload).OfType<ApprovalFlowStarted>()
        .FirstOrDefault()?.ApprovalRequestId ?? ApprovalId;

    // Whether a room requires approval can change at any time. Set it to what the command name says.
    private static Task SetRoomForAsync(ISekibanExecutor executor, string command) =>
        executor.ExecuteAsync(new UpdateRoom
        {
            RoomId = RoomId, Name = "Room", Location = "1F", Capacity = 4,
            RequiresApproval = command.EndsWith(ApprovalRoom, StringComparison.Ordinal)
        });

    private static Task QuickReserveAsync(ISekibanExecutor executor, Guid approvalId) =>
        executor.ExecuteAsync(new CreateQuickReservation
        {
            ReservationId = ReservationId, RoomId = RoomId, OrganizerId = UserId, OrganizerName = "Alice",
            StartTime = Start, EndTime = Start.AddHours(1), Purpose = "Sync", ApprovalRequestId = approvalId
        });

    private static Task HoldAsync(ISekibanExecutor executor, Guid approvalId) =>
        executor.ExecuteAsync(new CommitReservationHold { ReservationId = ReservationId, RequestedByUserId = UserId });

    private static Task DecideAsync(ISekibanExecutor executor, Guid approvalId, ApprovalDecision decision) =>
        executor.ExecuteAsync(new RecordApprovalDecision
            { ApprovalRequestId = approvalId, ReservationId = ReservationId, ApproverId = UserId, Decision = decision });

    private static ReservationHoldCommitted Hold(bool requiresApproval) => new(
        ReservationId, RoomId, UserId, "Alice", Start, Start.AddHours(1), "Sync", requiresApproval,
        requiresApproval ? ApprovalId : null, null);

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
