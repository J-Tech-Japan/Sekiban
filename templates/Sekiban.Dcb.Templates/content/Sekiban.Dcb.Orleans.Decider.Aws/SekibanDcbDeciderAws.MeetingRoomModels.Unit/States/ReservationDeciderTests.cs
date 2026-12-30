using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.Reservation;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.Reservation.Deciders;
using Dcb.MeetingRoomModels.Tags;

namespace SekibanDcbOrleans.MeetingRoomModels.Unit.States;

public class ReservationDeciderTests
{
    private readonly Guid _reservationId = Guid.NewGuid();
    private readonly Guid _roomId = Guid.NewGuid();
    private readonly Guid _organizerId = Guid.NewGuid();
    private readonly string _organizerName = "User One";
    private readonly DateTime _startTime = DateTime.UtcNow.AddHours(1);
    private readonly DateTime _endTime = DateTime.UtcNow.AddHours(2);

    [Fact]
    public void HoldRequiresFutureStartAndPositiveDuration()
    {
        var draft = new ReservationState.ReservationDraft { StartTime = _startTime, EndTime = _endTime };
        ReservationHoldCommittedDecider.Validate(draft, _startTime.AddTicks(-1));
        Assert.Throws<CommandRejectedException>(() => ReservationHoldCommittedDecider.Validate(draft, _startTime));
        Assert.Throws<CommandRejectedException>(() => ReservationHoldCommittedDecider.Validate(
            draft with { EndTime = _startTime }, _startTime.AddTicks(-1)));
    }

    [Fact]
    public void ConfirmIsPossibleUntilTheStart()
    {
        var held = new ReservationState.ReservationHeld { StartTime = _startTime, EndTime = _endTime };
        held.Confirm(_startTime.AddTicks(-1), null);
        Assert.Throws<CommandRejectedException>(() => held.Confirm(_startTime, null));
    }

    [Fact]
    public void CancelIsPossibleUntilTheEndOnceConfirmedAndAlwaysBefore()
    {
        var confirmed = new ReservationState.ReservationConfirmed { StartTime = _startTime, EndTime = _endTime };
        confirmed.Cancel("Mistake", _endTime.AddTicks(-1));
        Assert.Throws<CommandRejectedException>(() => confirmed.Cancel("Mistake", _endTime));
        new ReservationState.ReservationDraft { StartTime = _startTime, EndTime = _endTime }.Cancel("Mistake", _endTime);
        new ReservationState.ReservationHeld { StartTime = _startTime, EndTime = _endTime }.Cancel("Mistake", _endTime);
    }

    [Fact]
    public void RescheduleKeepsEverythingButTheTimes()
    {
        var confirmed = new ReservationState.ReservationConfirmed
        {
            ReservationId = _reservationId, RoomId = _roomId, OrganizerId = _organizerId, Purpose = "Sync",
            StartTime = Day(10, 9), EndTime = Day(10, 10)
        };
        var ev = confirmed.Reschedule(Day(11, 14), Day(11, 15), Day(1, 0));
        Assert.Equal((Day(10, 9), Day(10, 10)), (ev.PreviousStartTime, ev.PreviousEndTime));
        Assert.Equal(confirmed with { StartTime = Day(11, 14), EndTime = Day(11, 15) }, confirmed.Evolve(ev));
        Assert.Equal(
            new[] { $"{_roomId}_2030-05-10", $"{_roomId}_2030-05-11" },
            ev.GetEventWithTags().Tags.OfType<RoomDailyActivityTag>().Select(tag => tag.GetTagContent()));
    }

    // Each row breaks one rule. The reservation is on 10 May, 09:00 to 10:00.
    [Theory]
    [InlineData("approved", 1, 11, 14, 15, false, true)]
    [InlineData("has started", 10, 11, 14, 15, false, false)]
    [InlineData("must be in the future", 5, 4, 14, 15, false, false)]
    [InlineData("End time must be after", 1, 11, 14, 14, false, false)]
    [InlineData("same month", 1, 1, 14, 15, true, false)]
    [InlineData("already has this time", 1, 10, 9, 10, false, false)]
    public void RescheduleRejects(
        string message, int today, int day, int from, int to, bool nextMonth, bool approved)
    {
        var confirmed = new ReservationState.ReservationConfirmed
        {
            StartTime = Day(10, 9), EndTime = Day(10, 10), ApprovalRequestId = approved ? Guid.NewGuid() : null
        };
        var months = nextMonth ? 1 : 0;
        var error = Assert.Throws<CommandRejectedException>(() => confirmed.Reschedule(
            Day(day, from).AddMonths(months), Day(day, to).AddMonths(months), Day(today, 9)));
        Assert.Contains(message, error.Message);
    }

    private static DateTime Day(int day, int hour) => new(2030, 5, day, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ApprovalRulesApplyToHeldReservations()
    {
        var held = new ReservationState.ReservationHeld { StartTime = _startTime, EndTime = _endTime };
        Assert.Throws<CommandRejectedException>(() => ReservationRejectedDecider.Validate(held));
        var error = Assert.Throws<CommandRejectedException>(() =>
            ReservationConfirmedDecider.Validate(held with { RequiresApproval = true }, _startTime.AddTicks(-1)));
        Assert.Equal("Approval request is required before confirmation", error.Message);
    }

    [Fact]
    public void ReservationState_Empty_Should_Be_ReservationEmpty()
    {
        var empty = ReservationState.Empty;
        Assert.IsType<ReservationState.ReservationEmpty>(empty);
    }

    [Fact]
    public void ReservationDraftCreatedDecider_Should_Create_Draft()
    {
        var ev = new ReservationDraftCreated(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting");

        var state = ReservationDraftCreatedDecider.Create(ev);

        Assert.IsType<ReservationState.ReservationDraft>(state);
        Assert.Equal(_reservationId, state.ReservationId);
        Assert.Equal(_roomId, state.RoomId);
        Assert.Equal(_organizerId, state.OrganizerId);
        Assert.Equal("Team Meeting", state.Purpose);
    }

    [Fact]
    public void ReservationDraftCreatedDecider_Evolve_From_Empty_Should_Create_Draft()
    {
        var empty = ReservationState.Empty;
        var ev = new ReservationDraftCreated(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting");

        var state = empty.Evolve(ev);

        Assert.IsType<ReservationState.ReservationDraft>(state);
    }

    [Fact]
    public void ReservationDraftCreatedDecider_Evolve_From_NonEmpty_Should_Return_Same_State()
    {
        var existingDraft = new ReservationState.ReservationDraft(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Existing", []);
        var ev = new ReservationDraftCreated(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "New User", _startTime, _endTime, "New");

        var state = existingDraft.Evolve(ev);

        Assert.Same(existingDraft, state);
    }

    [Fact]
    public void ReservationHoldCommittedDecider_Should_Create_Held_Without_Approval()
    {
        var draft = new ReservationState.ReservationDraft(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", []);
        var ev = new ReservationHoldCommitted(
            _reservationId,
            _roomId,
            _organizerId,
            _organizerName,
            _startTime,
            _endTime,
            "Team Meeting",
            false,
            null,
            null);

        var state = draft.Evolve(ev);

        var held = Assert.IsType<ReservationState.ReservationHeld>(state);
        Assert.Equal(_reservationId, held.ReservationId);
        Assert.False(held.RequiresApproval);
        Assert.Null(held.ApprovalRequestId);
    }

    [Fact]
    public void ReservationHoldCommittedDecider_Should_Create_Held_With_Approval()
    {
        var approvalId = Guid.NewGuid();
        var draft = new ReservationState.ReservationDraft(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", []);
        var ev = new ReservationHoldCommitted(
            _reservationId,
            _roomId,
            _organizerId,
            _organizerName,
            _startTime,
            _endTime,
            "Team Meeting",
            true,
            approvalId,
            "Need approval");

        var state = draft.Evolve(ev);

        var held = Assert.IsType<ReservationState.ReservationHeld>(state);
        Assert.True(held.RequiresApproval);
        Assert.Equal(approvalId, held.ApprovalRequestId);
    }

    [Fact]
    public void ReservationConfirmedDecider_Should_Create_Confirmed()
    {
        var confirmTime = DateTime.UtcNow;
        var held = new ReservationState.ReservationHeld(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", [], false, null, null);
        var ev = new ReservationConfirmed(_reservationId, _roomId, _organizerId, _startTime, _endTime, "Team Meeting", confirmTime, "Approved");

        var state = held.Evolve(ev);

        var confirmed = Assert.IsType<ReservationState.ReservationConfirmed>(state);
        Assert.Equal(_reservationId, confirmed.ReservationId);
        Assert.Equal(confirmTime, confirmed.ConfirmedAt);
    }

    [Fact]
    public void ReservationCancelledDecider_Should_Cancel_From_Draft()
    {
        var cancelTime = DateTime.UtcNow;
        var draft = new ReservationState.ReservationDraft(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", []);
        var ev = new ReservationCancelled(_reservationId, _roomId, _startTime, _endTime, "Changed plans", cancelTime);

        var state = draft.Evolve(ev);

        var cancelled = Assert.IsType<ReservationState.ReservationCancelled>(state);
        Assert.Equal(_reservationId, cancelled.ReservationId);
        Assert.Equal("Changed plans", cancelled.Reason);
    }

    [Fact]
    public void ReservationCancelledDecider_Should_Cancel_From_Held()
    {
        var cancelTime = DateTime.UtcNow;
        var held = new ReservationState.ReservationHeld(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", [], false, null, null);
        var ev = new ReservationCancelled(_reservationId, _roomId, _startTime, _endTime, "Changed plans", cancelTime);

        var state = held.Evolve(ev);

        Assert.IsType<ReservationState.ReservationCancelled>(state);
    }

    [Fact]
    public void ReservationCancelledDecider_Should_Cancel_From_Confirmed()
    {
        var cancelTime = DateTime.UtcNow;
        var confirmed = new ReservationState.ReservationConfirmed(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", [], DateTime.UtcNow.AddMinutes(-5), null, null, null);
        var ev = new ReservationCancelled(_reservationId, _roomId, _startTime, _endTime, "Changed plans", cancelTime);

        var state = confirmed.Evolve(ev);

        Assert.IsType<ReservationState.ReservationCancelled>(state);
    }

    [Fact]
    public void ReservationRejectedDecider_Should_Reject_From_Held_Requiring_Approval()
    {
        var approvalId = Guid.NewGuid();
        var rejectTime = DateTime.UtcNow;
        var held = new ReservationState.ReservationHeld(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", [], true, approvalId, "Need approval");
        var ev = new ReservationRejected(_reservationId, _roomId, approvalId, "Not approved", rejectTime);

        var state = held.Evolve(ev);

        var rejected = Assert.IsType<ReservationState.ReservationRejected>(state);
        Assert.Equal(_reservationId, rejected.ReservationId);
        Assert.Equal(approvalId, rejected.ApprovalRequestId);
        Assert.Equal("Not approved", rejected.Reason);
    }

    [Fact]
    public void ReservationRejectedDecider_Should_Not_Reject_From_Held_Not_Requiring_Approval()
    {
        var rejectTime = DateTime.UtcNow;
        var held = new ReservationState.ReservationHeld(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting", [], false, null, null);
        var ev = new ReservationRejected(_reservationId, _roomId, Guid.NewGuid(), "Not approved", rejectTime);

        var state = held.Evolve(ev);

        Assert.Same(held, state); // Should return same state (idempotency)
    }

    [Fact]
    public void Full_Reservation_Lifecycle_Without_Approval()
    {
        // Start with empty
        ReservationState state = ReservationState.Empty;
        Assert.IsType<ReservationState.ReservationEmpty>(state);

        // Create draft
        state = state.Evolve(new ReservationDraftCreated(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting"));
        Assert.IsType<ReservationState.ReservationDraft>(state);

        // Commit hold
        state = state.Evolve(new ReservationHoldCommitted(
            _reservationId,
            _roomId,
            _organizerId,
            _organizerName,
            _startTime,
            _endTime,
            "Team Meeting",
            false,
            null,
            null));
        Assert.IsType<ReservationState.ReservationHeld>(state);

        // Confirm
        state = state.Evolve(new ReservationConfirmed(_reservationId, _roomId, _organizerId, _startTime, _endTime, "Team Meeting", DateTime.UtcNow, null));
        Assert.IsType<ReservationState.ReservationConfirmed>(state);
    }

    [Fact]
    public void Full_Reservation_Lifecycle_With_Cancellation()
    {
        // Start with empty
        ReservationState state = ReservationState.Empty;

        // Create draft
        state = state.Evolve(new ReservationDraftCreated(
            _reservationId, _roomId, _organizerId, _organizerName, _startTime, _endTime, "Team Meeting"));

        // Commit hold
        state = state.Evolve(new ReservationHoldCommitted(
            _reservationId,
            _roomId,
            _organizerId,
            _organizerName,
            _startTime,
            _endTime,
            "Team Meeting",
            false,
            null,
            null));

        // Cancel
        state = state.Evolve(new ReservationCancelled(_reservationId, _roomId, _startTime, _endTime, "Changed plans", DateTime.UtcNow));
        Assert.IsType<ReservationState.ReservationCancelled>(state);
    }
}
