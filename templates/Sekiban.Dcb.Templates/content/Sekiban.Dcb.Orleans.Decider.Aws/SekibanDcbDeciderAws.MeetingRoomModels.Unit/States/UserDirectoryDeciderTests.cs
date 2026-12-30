using Dcb.MeetingRoomModels.Events.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

namespace SekibanDcbOrleans.MeetingRoomModels.Unit.States;

public class UserDirectoryDeciderTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly DateTime _registeredAt = DateTime.UtcNow;

    #region UserRegistered Tests

    [Fact]
    public void UserDirectoryState_Empty_Should_Be_UserDirectoryEmpty()
    {
        var state = UserDirectoryState.Empty;

        Assert.IsType<UserDirectoryState.UserDirectoryEmpty>(state);
    }

    [Fact]
    public void UserRegisteredDecider_Create_Should_Return_Active_State()
    {
        var ev = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);

        var state = UserRegisteredDecider.Create(ev);

        Assert.Equal(_userId, state.UserId);
        Assert.Equal("John Doe", state.DisplayName);
        Assert.Equal("john@example.com", state.Email);
        Assert.Equal("Engineering", state.Department);
        Assert.Equal(_registeredAt, state.RegisteredAt);
        Assert.Equal(UserDirectoryState.DefaultMonthlyReservationLimit, state.MonthlyReservationLimit);
    }

    [Fact]
    public void UserRegisteredDecider_Evolve_From_Empty_Should_Return_Active_State()
    {
        var state = UserDirectoryState.Empty;
        var ev = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);

        var newState = state.Evolve(ev);

        var active = Assert.IsType<UserDirectoryState.UserDirectoryActive>(newState);
        Assert.Equal(_userId, active.UserId);
    }

    [Fact]
    public void Register_Should_Return_The_Event()
    {
        var registered = new UserDirectoryState.UserDirectoryEmpty().Register(
            _userId, "John Doe", "john@example.com", "Engineering", _registeredAt, 7);

        Assert.Equal(new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt, 7), registered);
    }

    #endregion

    #region UserProfileUpdated Tests

    [Fact]
    public void UserProfileUpdatedDecider_Evolve_Should_Update_Profile()
    {
        var registerEvent = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);
        var state = UserDirectoryState.Empty.Evolve(registerEvent);

        var updateEvent = new UserProfileUpdated(_userId, "John Smith", "john.smith@example.com", "Sales");
        var newState = state.Evolve(updateEvent);

        var active = Assert.IsType<UserDirectoryState.UserDirectoryActive>(newState);
        Assert.Equal("John Smith", active.DisplayName);
        Assert.Equal("john.smith@example.com", active.Email);
        Assert.Equal("Sales", active.Department);
        Assert.Equal(_registeredAt, active.RegisteredAt); // Original registration date preserved
        Assert.Equal(UserDirectoryState.DefaultMonthlyReservationLimit, active.MonthlyReservationLimit);
    }

    [Fact]
    public void ChangeMonthlyReservationLimit_Should_Keep_The_Profile()
    {
        var state = UserRegisteredDecider.Create(
            new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt));

        Assert.Equal(
            new UserProfileUpdated(_userId, "John Doe", "john@example.com", "Engineering", 9),
            state.ChangeMonthlyReservationLimit(9));
    }

    #endregion

    #region UserDeactivated Tests

    [Fact]
    public void UserDeactivatedDecider_Evolve_Should_Return_Deactivated_State()
    {
        var registerEvent = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);
        var state = UserDirectoryState.Empty.Evolve(registerEvent);

        var deactivatedAt = DateTime.UtcNow;
        var deactivateEvent = new UserDeactivated(_userId, "Left company", deactivatedAt);
        var newState = state.Evolve(deactivateEvent);

        var deactivated = Assert.IsType<UserDirectoryState.UserDirectoryDeactivated>(newState);
        Assert.Equal(_userId, deactivated.UserId);
        Assert.Equal("John Doe", deactivated.DisplayName);
        Assert.Equal("Left company", deactivated.DeactivationReason);
        Assert.Equal(deactivatedAt, deactivated.DeactivatedAt);
    }

    [Fact]
    public void Deactivate_Should_Return_The_Event()
    {
        var state = UserRegisteredDecider.Create(
            new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt));

        Assert.Equal(new UserDeactivated(_userId, "Left company", _registeredAt), state.Deactivate("Left company", _registeredAt));
    }

    #endregion

    #region UserReactivated Tests

    [Fact]
    public void UserReactivatedDecider_Evolve_Should_Return_Active_State()
    {
        // Register -> Deactivate -> Reactivate
        var registerEvent = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);
        var deactivateEvent = new UserDeactivated(_userId, "Left company", DateTime.UtcNow);
        var reactivateEvent = new UserReactivated(_userId, DateTime.UtcNow);

        var state = UserDirectoryState.Empty
            .Evolve(registerEvent)
            .Evolve(deactivateEvent)
            .Evolve(reactivateEvent);

        var active = Assert.IsType<UserDirectoryState.UserDirectoryActive>(state);
        Assert.Equal(_userId, active.UserId);
        Assert.Equal("John Doe", active.DisplayName);
    }

    [Fact]
    public void Reactivate_Should_Return_The_Event()
    {
        var state = UserRegisteredDecider.Create(
            new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt));

        var deactivated = Assert.IsType<UserDirectoryState.UserDirectoryDeactivated>(
            state.Evolve(state.Deactivate("Left company", _registeredAt)));

        Assert.Equal(new UserReactivated(_userId, _registeredAt), deactivated.Reactivate(_registeredAt));
    }

    #endregion

    #region State Transition Scenarios

    [Fact]
    public void UserDirectory_Full_Lifecycle_Should_Work()
    {
        var state = UserDirectoryState.Empty;

        // Register
        var registerEvent = new UserRegistered(_userId, "John Doe", "john@example.com", "Engineering", _registeredAt);
        state = state.Evolve(registerEvent);
        Assert.IsType<UserDirectoryState.UserDirectoryActive>(state);

        // Update profile
        var updateEvent = new UserProfileUpdated(_userId, "John Smith", "john.smith@example.com", "Sales");
        state = state.Evolve(updateEvent);
        var active = Assert.IsType<UserDirectoryState.UserDirectoryActive>(state);
        Assert.Equal("John Smith", active.DisplayName);

        // Deactivate
        var deactivateEvent = new UserDeactivated(_userId, "Temporary leave", DateTime.UtcNow);
        state = state.Evolve(deactivateEvent);
        Assert.IsType<UserDirectoryState.UserDirectoryDeactivated>(state);

        // Reactivate
        var reactivateEvent = new UserReactivated(_userId, DateTime.UtcNow);
        state = state.Evolve(reactivateEvent);
        active = Assert.IsType<UserDirectoryState.UserDirectoryActive>(state);
        Assert.Equal("John Smith", active.DisplayName); // Profile preserved after reactivation
    }

    #endregion
}
