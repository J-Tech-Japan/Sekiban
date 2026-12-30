using Dcb.MeetingRoomModels.Events.UserAccess;
namespace Dcb.MeetingRoomModels.States.UserAccess.Deciders;

/// <summary>
///     Decider for UserAccessReactivated event
/// </summary>
public static class UserAccessReactivatedDecider
{
    /// <summary>
    ///     Undo a deactivation. The roles are as before.
    /// </summary>
    public static UserAccessReactivated Reactivate(
        this UserAccessState.UserAccessDeactivated deactivated,
        DateTime reactivatedAt) =>
        new(deactivated.UserId, reactivatedAt);

    /// <summary>
    ///     Apply UserAccessReactivated event to UserAccessState
    /// </summary>
    public static UserAccessState Evolve(this UserAccessState state, UserAccessReactivated reactivated) =>
        state switch
        {
            UserAccessState.UserAccessDeactivated deactivated => new UserAccessState.UserAccessActive(
                deactivated.UserId,
                deactivated.Roles,
                deactivated.GrantedAt),
            // Ignored: the access is not deactivated
            UserAccessState.UserAccessEmpty
                or UserAccessState.UserAccessActive => state,
            _ => throw new InvalidOperationException($"Unknown user access state {state.GetType().Name}")
        };
}
