using Dcb.MeetingRoomModels.Events.UserDirectory;
namespace Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

/// <summary>
///     Decider for UserDeactivated event
/// </summary>
public static class UserDeactivatedDecider
{
    /// <summary>
    ///     Deactivate an active user.
    /// </summary>
    public static UserDeactivated Deactivate(
        this UserDirectoryState.UserDirectoryActive active,
        string? reason,
        DateTime deactivatedAt) =>
        new(active.UserId, reason, deactivatedAt);

    /// <summary>
    ///     Apply UserDeactivated event to UserDirectoryState
    /// </summary>
    public static UserDirectoryState Evolve(this UserDirectoryState state, UserDeactivated deactivated) =>
        state switch
        {
            UserDirectoryState.UserDirectoryActive active => new UserDirectoryState.UserDirectoryDeactivated(
                active.UserId,
                active.DisplayName,
                active.Email,
                active.Department,
                active.RegisteredAt,
                active.MonthlyReservationLimit,
                deactivated.Reason,
                deactivated.DeactivatedAt),
            // Ignored: there is no active user to deactivate
            UserDirectoryState.UserDirectoryEmpty
                or UserDirectoryState.UserDirectoryDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user directory state {state.GetType().Name}")
        };
}
