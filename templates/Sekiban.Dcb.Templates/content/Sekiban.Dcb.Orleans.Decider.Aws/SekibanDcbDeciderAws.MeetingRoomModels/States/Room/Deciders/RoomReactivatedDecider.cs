using Dcb.MeetingRoomModels.Events.Room;
namespace Dcb.MeetingRoomModels.States.Room.Deciders;

/// <summary>
///     Decider for RoomReactivated event
/// </summary>
public static class RoomReactivatedDecider
{
    public static void Validate(this RoomState state)
    {
        if (state.IsActive)
        {
            throw new CommandRejectedException("Room is already active");
        }
    }

    /// <summary>
    ///     Apply RoomReactivated event to RoomState
    /// </summary>
    public static RoomState Evolve(this RoomState state, RoomReactivated reactivated) =>
        state with { IsActive = true };
}
