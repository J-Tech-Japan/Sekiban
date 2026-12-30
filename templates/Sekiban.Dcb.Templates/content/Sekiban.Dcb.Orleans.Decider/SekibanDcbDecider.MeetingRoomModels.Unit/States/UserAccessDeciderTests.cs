using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess.Deciders;

namespace SekibanDcbOrleans.MeetingRoomModels.Unit.States;

public class UserAccessDeciderTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly DateTime _grantedAt = DateTime.UtcNow;

    #region UserAccessGranted Tests

    [Fact]
    public void UserAccessState_Empty_Should_Be_UserAccessEmpty()
    {
        var state = UserAccessState.Empty;

        Assert.IsType<UserAccessState.UserAccessEmpty>(state);
    }

    [Fact]
    public void UserAccessGrantedDecider_Create_Should_Return_Active_State_With_Initial_Role()
    {
        var ev = new UserAccessGranted(_userId, "User", _grantedAt);

        var state = UserAccessGrantedDecider.Create(ev);

        Assert.Equal(_userId, state.UserId);
        Assert.Single(state.Roles);
        Assert.Contains("User", state.Roles);
        Assert.Equal(_grantedAt, state.GrantedAt);
    }

    [Fact]
    public void UserAccessGrantedDecider_Evolve_From_Empty_Should_Return_Active_State()
    {
        var state = UserAccessState.Empty;
        var ev = new UserAccessGranted(_userId, "User", _grantedAt);

        var newState = state.Evolve(ev);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(newState);
        Assert.Equal(_userId, active.UserId);
        Assert.Contains("User", active.Roles);
    }

    [Fact]
    public void Grant_Should_Return_The_Event()
    {
        Assert.Equal(
            new UserAccessGranted(_userId, "User", _grantedAt),
            new UserAccessState.UserAccessEmpty().Grant(_userId, "User", _grantedAt));
    }

    #endregion

    #region UserRoleGranted Tests

    [Fact]
    public void UserRoleGrantedDecider_Evolve_Should_Add_Role()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var state = UserAccessState.Empty.Evolve(grantAccessEvent);

        var grantRoleEvent = new UserRoleGranted(_userId, "Admin", DateTime.UtcNow);
        var newState = state.Evolve(grantRoleEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(newState);
        Assert.Equal(2, active.Roles.Count);
        Assert.Contains("User", active.Roles);
        Assert.Contains("Admin", active.Roles);
    }

    [Fact]
    public void UserRoleGrantedDecider_Evolve_Duplicate_Role_Should_Not_Add()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var state = UserAccessState.Empty.Evolve(grantAccessEvent);

        var grantRoleEvent = new UserRoleGranted(_userId, "User", DateTime.UtcNow);
        var newState = state.Evolve(grantRoleEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(newState);
        Assert.Single(active.Roles); // Still just one "User" role
    }

    [Fact]
    public void GrantRole_Should_Return_The_Event()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        Assert.Equal(new UserRoleGranted(_userId, "Admin", _grantedAt), state.GrantRole("Admin", _grantedAt));
    }

    [Fact]
    public void GrantRole_Should_Reject_A_Role_The_User_Has()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        Assert.Throws<CommandRejectedException>(() => state.GrantRole("User", _grantedAt));
    }

    #endregion

    #region UserRoleRevoked Tests

    [Fact]
    public void UserRoleRevokedDecider_Evolve_Should_Remove_Role()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var grantRoleEvent = new UserRoleGranted(_userId, "Admin", DateTime.UtcNow);
        var state = UserAccessState.Empty
            .Evolve(grantAccessEvent)
            .Evolve(grantRoleEvent);

        var revokeEvent = new UserRoleRevoked(_userId, "Admin", DateTime.UtcNow);
        var newState = state.Evolve(revokeEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(newState);
        Assert.Single(active.Roles);
        Assert.Contains("User", active.Roles);
        Assert.DoesNotContain("Admin", active.Roles);
    }

    [Fact]
    public void UserRoleRevokedDecider_Evolve_NonExistent_Role_Should_Not_Change()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var state = UserAccessState.Empty.Evolve(grantAccessEvent);

        var revokeEvent = new UserRoleRevoked(_userId, "NonExistent", DateTime.UtcNow);
        var newState = state.Evolve(revokeEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(newState);
        Assert.Single(active.Roles);
        Assert.Contains("User", active.Roles);
    }

    [Fact]
    public void RevokeRole_Should_Return_The_Event()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        Assert.Equal(new UserRoleRevoked(_userId, "User", _grantedAt), state.RevokeRole("User", _grantedAt));
    }

    [Fact]
    public void RevokeRole_Should_Reject_A_Role_The_User_Does_Not_Have()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        Assert.Throws<CommandRejectedException>(() => state.RevokeRole("Admin", _grantedAt));
    }

    #endregion

    #region UserAccessDeactivated Tests

    [Fact]
    public void UserAccessDeactivatedDecider_Evolve_Should_Return_Deactivated_State()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var state = UserAccessState.Empty.Evolve(grantAccessEvent);

        var deactivatedAt = DateTime.UtcNow;
        var deactivateEvent = new UserAccessDeactivated(_userId, "Security violation", deactivatedAt);
        var newState = state.Evolve(deactivateEvent);

        var deactivated = Assert.IsType<UserAccessState.UserAccessDeactivated>(newState);
        Assert.Equal(_userId, deactivated.UserId);
        Assert.Single(deactivated.Roles);
        Assert.Equal("Security violation", deactivated.DeactivationReason);
        Assert.Equal(deactivatedAt, deactivated.DeactivatedAt);
    }

    [Fact]
    public void Deactivate_Should_Return_The_Event()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        Assert.Equal(new UserAccessDeactivated(_userId, "Left company", _grantedAt), state.Deactivate("Left company", _grantedAt));
    }

    #endregion

    #region UserAccessReactivated Tests

    [Fact]
    public void UserAccessReactivatedDecider_Evolve_Should_Return_Active_State()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var grantRoleEvent = new UserRoleGranted(_userId, "Admin", DateTime.UtcNow);
        var deactivateEvent = new UserAccessDeactivated(_userId, "Temporary", DateTime.UtcNow);
        var reactivateEvent = new UserAccessReactivated(_userId, DateTime.UtcNow);

        var state = UserAccessState.Empty
            .Evolve(grantAccessEvent)
            .Evolve(grantRoleEvent)
            .Evolve(deactivateEvent)
            .Evolve(reactivateEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.Equal(_userId, active.UserId);
        Assert.Equal(2, active.Roles.Count);
        Assert.Contains("User", active.Roles);
        Assert.Contains("Admin", active.Roles);
    }

    [Fact]
    public void Reactivate_Should_Return_The_Event()
    {
        var state = UserAccessGrantedDecider.Create(new UserAccessGranted(_userId, "User", _grantedAt));

        var deactivated = Assert.IsType<UserAccessState.UserAccessDeactivated>(
            state.Evolve(state.Deactivate("Left company", _grantedAt)));

        Assert.Equal(new UserAccessReactivated(_userId, _grantedAt), deactivated.Reactivate(_grantedAt));
    }

    #endregion

    #region State Transition Scenarios

    [Fact]
    public void UserAccess_Full_Lifecycle_Should_Work()
    {
        var state = UserAccessState.Empty;

        // Grant access
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        state = state.Evolve(grantAccessEvent);
        var active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.Single(active.Roles);

        // Add roles
        state = state.Evolve(new UserRoleGranted(_userId, "Admin", DateTime.UtcNow));
        state = state.Evolve(new UserRoleGranted(_userId, "Approver", DateTime.UtcNow));
        active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.Equal(3, active.Roles.Count);

        // Remove a role
        state = state.Evolve(new UserRoleRevoked(_userId, "Approver", DateTime.UtcNow));
        active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.Equal(2, active.Roles.Count);
        Assert.DoesNotContain("Approver", active.Roles);

        // Deactivate
        state = state.Evolve(new UserAccessDeactivated(_userId, "Audit pending", DateTime.UtcNow));
        Assert.IsType<UserAccessState.UserAccessDeactivated>(state);

        // Reactivate
        state = state.Evolve(new UserAccessReactivated(_userId, DateTime.UtcNow));
        active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.Equal(2, active.Roles.Count); // Roles preserved after reactivation
        Assert.Contains("User", active.Roles);
        Assert.Contains("Admin", active.Roles);
    }

    [Fact]
    public void UserAccessActive_HasRole_Should_Return_True_For_Existing_Role()
    {
        var grantAccessEvent = new UserAccessGranted(_userId, "User", _grantedAt);
        var grantRoleEvent = new UserRoleGranted(_userId, "Admin", DateTime.UtcNow);

        var state = UserAccessState.Empty
            .Evolve(grantAccessEvent)
            .Evolve(grantRoleEvent);

        var active = Assert.IsType<UserAccessState.UserAccessActive>(state);
        Assert.True(active.HasRole("User"));
        Assert.True(active.HasRole("Admin"));
        Assert.False(active.HasRole("SuperAdmin"));
    }

    #endregion
}
