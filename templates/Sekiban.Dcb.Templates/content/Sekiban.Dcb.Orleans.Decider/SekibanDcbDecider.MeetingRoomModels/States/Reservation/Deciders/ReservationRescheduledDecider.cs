using Dcb.MeetingRoomModels.Events.Reservation;
namespace Dcb.MeetingRoomModels.States.Reservation.Deciders;

/// <summary>
///     Decider for ReservationRescheduled event
/// </summary>
public static class ReservationRescheduledDecider
{
    /// <summary>
    ///     Move the reservation to another time. Possible only for a confirmed reservation that has not started
    ///     and did not need approval.
    /// </summary>
    public static ReservationRescheduled Reschedule(
        this ReservationState.ReservationConfirmed confirmed,
        DateTime startTime,
        DateTime endTime,
        DateTime nowUtc)
    {
        Validate(confirmed, startTime, endTime, nowUtc);
        return new ReservationRescheduled(
            confirmed.ReservationId,
            confirmed.RoomId,
            confirmed.OrganizerId,
            confirmed.StartTime,
            confirmed.EndTime,
            startTime,
            endTime,
            confirmed.Purpose,
            nowUtc);
    }

    /// <summary>
    ///     Validate preconditions for rescheduling
    /// </summary>
    public static void Validate(
        this ReservationState.ReservationConfirmed state,
        DateTime startTime,
        DateTime endTime,
        DateTime nowUtc)
    {
        if (state.ApprovalRequestId != null)
        {
            // The approval was given for the old time
            throw new CommandRejectedException(
                "An approved reservation cannot be moved. Cancel it and ask for approval of the new time");
        }

        if (state.StartTime <= nowUtc)
        {
            throw new CommandRejectedException("A reservation that has started cannot be moved");
        }

        if (startTime <= nowUtc)
        {
            throw new CommandRejectedException("The new start time must be in the future");
        }

        if (endTime <= startTime)
        {
            throw new CommandRejectedException("End time must be after start time");
        }

        // The monthly limit counts a reservation in the month of its draft
        if ((startTime.Year, startTime.Month) != (state.StartTime.Year, state.StartTime.Month))
        {
            throw new CommandRejectedException("A reservation can only be moved within the same month");
        }

        if (startTime == state.StartTime && endTime == state.EndTime)
        {
            throw new CommandRejectedException("The reservation already has this time");
        }
    }

    /// <summary>
    ///     Apply ReservationRescheduled event to ReservationState
    /// </summary>
    public static ReservationState Evolve(this ReservationState state, ReservationRescheduled rescheduled) =>
        state switch
        {
            ReservationState.ReservationConfirmed confirmed => confirmed with
            {
                StartTime = rescheduled.StartTime,
                EndTime = rescheduled.EndTime
            },
            // Ignored: only a confirmed reservation can be moved
            ReservationState.ReservationEmpty
                or ReservationState.ReservationDraft
                or ReservationState.ReservationHeld
                or ReservationState.ReservationCancelled
                or ReservationState.ReservationRejected => state,
            _ => throw new InvalidOperationException($"Unknown reservation state {state.GetType().Name}")
        };
}
