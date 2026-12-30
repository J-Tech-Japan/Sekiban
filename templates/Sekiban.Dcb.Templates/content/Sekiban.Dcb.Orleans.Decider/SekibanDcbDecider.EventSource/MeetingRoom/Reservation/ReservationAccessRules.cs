namespace Dcb.EventSource.MeetingRoom.Reservation;

/// <summary>
///     Who may act on a reservation. The API sets the acting user, and whether this user is an
///     administrator, on the command. They never come from the request body.
/// </summary>
internal static class ReservationAccessRules
{
    internal static bool IsOrganizerOrAdmin(Guid actingUserId, bool actingUserIsAdmin, Guid organizerId) =>
        actingUserIsAdmin || (actingUserId != Guid.Empty && actingUserId == organizerId);
}
