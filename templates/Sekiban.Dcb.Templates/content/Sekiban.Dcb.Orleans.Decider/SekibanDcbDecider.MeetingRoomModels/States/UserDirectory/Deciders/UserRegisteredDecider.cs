using Dcb.MeetingRoomModels.Events.UserDirectory;
namespace Dcb.MeetingRoomModels.States.UserDirectory.Deciders;

/// <summary>
///     Decider for UserRegistered event
/// </summary>
public static class UserRegisteredDecider
{
    /// <summary>
    ///     Register a new user.
    /// </summary>
    public static UserRegistered Register(
        this UserDirectoryState.UserDirectoryEmpty _,
        Guid userId,
        string displayName,
        string email,
        string? department,
        DateTime registeredAt,
        int monthlyReservationLimit) =>
        new(userId, displayName, email, department, registeredAt, monthlyReservationLimit);

    /// <summary>
    ///     Create a new UserDirectoryState from UserRegistered event
    /// </summary>
    public static UserDirectoryState.UserDirectoryActive Create(UserRegistered registered) =>
        new(
            registered.UserId,
            registered.DisplayName,
            registered.Email,
            registered.Department,
            registered.RegisteredAt,
            registered.MonthlyReservationLimit);

    /// <summary>
    ///     Apply UserRegistered event to UserDirectoryState
    /// </summary>
    public static UserDirectoryState Evolve(this UserDirectoryState state, UserRegistered registered) =>
        state switch
        {
            UserDirectoryState.UserDirectoryEmpty => Create(registered),
            // Ignored: the user is already registered
            UserDirectoryState.UserDirectoryActive
                or UserDirectoryState.UserDirectoryDeactivated => state,
            _ => throw new InvalidOperationException($"Unknown user directory state {state.GetType().Name}")
        };
}
