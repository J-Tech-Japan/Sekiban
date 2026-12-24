using Dcb.MeetingRoomModels.Events.UserDirectory;
namespace Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

/// <summary>
///     Decider for UserReactivated event
/// </summary>
public static class UserReactivatedDecider
{
    /// <summary>
    ///     Validate preconditions for reactivating a user
    /// </summary>
    public static void Validate(this UserDirectoryState.UserDirectoryDeactivated state)
    {
        // The parameter type enforces the only precondition.
    }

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
                deactivated.MonthlyReservationLimit,
                deactivated.ExternalIdentities),
            _ => state
        };
}
