using Dcb.MeetingRoomModels.Events.UserAccess;
namespace Dcb.MeetingRoomModels.States.UserAccess.Deciders;

/// <summary>
///     Decider for UserAccessDeactivated event
/// </summary>
public static class UserAccessDeactivatedDecider
{
    /// <summary>
    ///     Take away access. The roles are kept for a reactivation.
    /// </summary>
    public static UserAccessDeactivated Deactivate(
        this UserAccessState.UserAccessActive active,
        string? reason,
        DateTime deactivatedAt) =>
        new(active.UserId, reason, deactivatedAt);

    /// <summary>
    ///     Apply UserAccessDeactivated event to UserAccessState
    /// </summary>
    public static UserAccessState Evolve(this UserAccessState state, UserAccessDeactivated deactivated) =>
        state switch
        {
            UserAccessState.UserAccessActive active => new UserAccessState.UserAccessDeactivated(
                active.UserId,
                active.Roles,
                active.GrantedAt,
                deactivated.Reason,
                deactivated.DeactivatedAt),
            // Ignored: there is no active access to take away
            UserAccessState.UserAccessEmpty
                or UserAccessState.UserAccessDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user access state {state.GetType().Name}")
        };
}
