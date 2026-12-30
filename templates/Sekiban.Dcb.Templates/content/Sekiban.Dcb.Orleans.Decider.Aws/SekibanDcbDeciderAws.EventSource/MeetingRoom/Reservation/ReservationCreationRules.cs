using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserMonthlyReservation;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Tags;

namespace Dcb.EventSource.MeetingRoom.Reservation;

internal static class ReservationCreationRules
{
    internal static List<string> NormalizeSelectedEquipment(List<string> selectedEquipment, List<string> roomEquipment)
    {
        var catalog = roomEquipment
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in selectedEquipment.Where(item => !string.IsNullOrWhiteSpace(item))
                     .Select(item => item.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!catalog.TryGetValue(item, out var spelling))
            {
                throw new CommandRejectedException($"Selected equipment is not available in this room: {item}");
            }
            result.Add(spelling);
        }
        return result;
    }

    /// <param name="organizerIsAdmin">
    ///     Whether the organizer (the acting user) is an administrator, from the authenticated role.
    ///     Administrators are exempt from the booking window and the monthly limit.
    /// </param>
    internal static async Task ValidateAsync(ICommandContext context, Guid organizerId, DateTime startTime, bool organizerIsAdmin)
    {
        // Nobody reserves with a deactivated account, not even an administrator.
        var organizer = (await context.GetStateAsync<UserDirectoryProjector>(new UserTag(organizerId))).Payload;
        if (organizer is UserDirectoryState.UserDirectoryDeactivated)
        {
            throw new CommandRejectedException("User is deactivated.");
        }

        if (!organizerIsAdmin)
        {
            ValidateReservationMonth(startTime, DateTime.UtcNow);

            var monthlyLimit = GetMonthlyReservationLimit(organizer);
            var monthTag = UserMonthlyReservationTag.FromStartTime(organizerId, startTime);
            var monthlyStateTyped = await context.GetStateAsync<UserMonthlyReservationProjector>(monthTag);
            var monthlyState = monthlyStateTyped.Payload as UserMonthlyReservationState ?? UserMonthlyReservationState.Empty;
            if (monthlyState.RequestsCountedTowardLimit >= monthlyLimit)
            {
                throw new CommandRejectedException($"Monthly reservation limit exceeded ({monthlyLimit}).");
            }
        }
    }

    private static int GetMonthlyReservationLimit(ITagStatePayload organizer)
    {
        var limit = organizer is UserDirectoryState.UserDirectoryActive active
            ? active.MonthlyReservationLimit
            : UserDirectoryState.DefaultMonthlyReservationLimit;

        if (limit <= 0)
        {
            throw new CommandRejectedException("Monthly reservation limit is not configured for this user.");
        }

        return limit;
    }

    private static void ValidateReservationMonth(DateTime startTime, DateTime nowUtc)
    {
        var startMonth = new DateOnly(startTime.Year, startTime.Month, 1);
        var currentMonth = new DateOnly(nowUtc.Year, nowUtc.Month, 1);
        var nextMonth = currentMonth.AddMonths(1);

        if (startMonth != currentMonth && startMonth != nextMonth)
        {
            throw new CommandRejectedException("Reservations can only be made for this month or next month.");
        }
    }
}
