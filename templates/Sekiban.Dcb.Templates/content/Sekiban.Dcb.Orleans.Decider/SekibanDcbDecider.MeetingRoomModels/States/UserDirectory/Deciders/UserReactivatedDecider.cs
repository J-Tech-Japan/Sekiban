using Dcb.MeetingRoomModels.Events.UserDirectory;
namespace Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

/// <summary>
///     Decider for UserReactivated event
/// </summary>
public static class UserReactivatedDecider
{
    /// <summary>
    ///     Undo a deactivation. The profile is as before.
    /// </summary>
    public static UserReactivated Reactivate(
        this UserDirectoryState.UserDirectoryDeactivated deactivated,
        DateTime reactivatedAt) =>
        new(deactivated.UserId, reactivatedAt);

    /// <summary>
    ///     Apply UserReactivated event to UserDirectoryState
    /// </summary>
    public static UserDirectoryState Evolve(this UserDirectoryState state, UserReactivated reactivated) =>
        state switch
        {
            UserDirectoryState.UserDirectoryDeactivated deactivated => new UserDirectoryState.UserDirectoryActive(
                deactivated.UserId,
                deactivated.DisplayName,
                deactivated.Email,
                deactivated.Department,
                deactivated.RegisteredAt,
                deactivated.MonthlyReservationLimit),
            // Ignored: the user is not deactivated
            UserDirectoryState.UserDirectoryEmpty
                or UserDirectoryState.UserDirectoryActive => state,
            _ => throw new InvalidOperationException($"Unknown user directory state {state.GetType().Name}")
        };
}
