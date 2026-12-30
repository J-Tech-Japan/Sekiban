using Dcb.MeetingRoomModels.Events.UserAccess;
namespace Dcb.MeetingRoomModels.States.UserAccess.Deciders;

/// <summary>
///     Decider for UserRoleGranted event
/// </summary>
public static class UserRoleGrantedDecider
{
    /// <summary>
    ///     Give an active user another role.
    /// </summary>
    public static UserRoleGranted GrantRole(
        this UserAccessState.UserAccessActive active,
        string role,
        DateTime grantedAt)
    {
        Validate(active, role);
        return new UserRoleGranted(active.UserId, role, grantedAt);
    }

    /// <summary>
    ///     Validate preconditions for granting a role
    /// </summary>
    public static void Validate(this UserAccessState.UserAccessActive state, string role)
    {
        if (state.HasRole(role))
        {
            throw new CommandRejectedException($"User already has role: {role}");
        }
    }

    /// <summary>
    ///     Apply UserRoleGranted event to UserAccessState
    /// </summary>
    public static UserAccessState Evolve(this UserAccessState state, UserRoleGranted granted) =>
        state switch
        {
            UserAccessState.UserAccessActive active when !active.HasRole(granted.Role) =>
                active with { Roles = [..active.Roles, granted.Role] },
            // Ignored: the user already has the role, or has no active access
            UserAccessState.UserAccessEmpty
                or UserAccessState.UserAccessActive
                or UserAccessState.UserAccessDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user access state {state.GetType().Name}")
        };
}
