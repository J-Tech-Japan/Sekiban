using Dcb.MeetingRoomModels.Events.UserAccess;
namespace Dcb.MeetingRoomModels.States.UserAccess.Deciders;

/// <summary>
///     Decider for UserRoleRevoked event
/// </summary>
public static class UserRoleRevokedDecider
{
    /// <summary>
    ///     Take a role away from an active user. The user keeps access, even without any role.
    /// </summary>
    public static UserRoleRevoked RevokeRole(
        this UserAccessState.UserAccessActive active,
        string role,
        DateTime revokedAt)
    {
        Validate(active, role);
        return new UserRoleRevoked(active.UserId, role, revokedAt);
    }

    /// <summary>
    ///     Validate preconditions for revoking a role
    /// </summary>
    public static void Validate(this UserAccessState.UserAccessActive state, string role)
    {
        if (!state.HasRole(role))
        {
            throw new CommandRejectedException($"User does not have role: {role}");
        }
    }

    /// <summary>
    ///     Apply UserRoleRevoked event to UserAccessState
    /// </summary>
    public static UserAccessState Evolve(this UserAccessState state, UserRoleRevoked revoked) =>
        state switch
        {
            UserAccessState.UserAccessActive active when active.HasRole(revoked.Role) =>
                active with { Roles = active.Roles.Where(r => r != revoked.Role).ToList() },
            // Ignored: the user does not have the role, or has no active access
            UserAccessState.UserAccessEmpty
                or UserAccessState.UserAccessActive
                or UserAccessState.UserAccessDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user access state {state.GetType().Name}")
        };
}
