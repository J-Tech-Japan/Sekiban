using Dcb.MeetingRoomModels.Events.UserAccess;
namespace Dcb.MeetingRoomModels.States.UserAccess.Deciders;

/// <summary>
///     Decider for UserAccessGranted event
/// </summary>
public static class UserAccessGrantedDecider
{
    /// <summary>
    ///     Give a user access, with a first role.
    /// </summary>
    public static UserAccessGranted Grant(
        this UserAccessState.UserAccessEmpty _,
        Guid userId,
        string initialRole,
        DateTime grantedAt) =>
        new(userId, initialRole, grantedAt);

    /// <summary>
    ///     Create a new UserAccessState from UserAccessGranted event
    /// </summary>
    public static UserAccessState.UserAccessActive Create(UserAccessGranted granted) =>
        new(
            granted.UserId,
            [granted.InitialRole],
            granted.GrantedAt);

    /// <summary>
    ///     Apply UserAccessGranted event to UserAccessState
    /// </summary>
    public static UserAccessState Evolve(this UserAccessState state, UserAccessGranted granted) =>
        state switch
        {
            UserAccessState.UserAccessEmpty => Create(granted),
            // Ignored: the user already has access
            UserAccessState.UserAccessActive
                or UserAccessState.UserAccessDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user access state {state.GetType().Name}")
        };
}
