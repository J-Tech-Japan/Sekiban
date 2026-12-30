using Dcb.MeetingRoomModels.Events.UserDirectory;
namespace Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

/// <summary>
///     Decider for UserProfileUpdated event
/// </summary>
public static class UserProfileUpdatedDecider
{
    /// <summary>
    ///     Change the monthly limit and keep the rest of the profile.
    /// </summary>
    public static UserProfileUpdated ChangeMonthlyReservationLimit(
        this UserDirectoryState.UserDirectoryActive active,
        int monthlyReservationLimit) =>
        new(active.UserId, active.DisplayName, active.Email, active.Department, monthlyReservationLimit);

    /// <summary>
    ///     Apply UserProfileUpdated event to UserDirectoryState
    /// </summary>
    public static UserDirectoryState Evolve(this UserDirectoryState state, UserProfileUpdated updated) =>
        state switch
        {
            UserDirectoryState.UserDirectoryActive active => active with
            {
                DisplayName = updated.DisplayName,
                Email = updated.Email,
                Department = updated.Department,
                MonthlyReservationLimit = updated.MonthlyReservationLimit
            },
            // Ignored: only an active user has a profile to update
            UserDirectoryState.UserDirectoryEmpty
                or UserDirectoryState.UserDirectoryDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user directory state {state.GetType().Name}")
        };
}
