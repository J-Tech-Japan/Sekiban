using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.Room;
using Dcb.MeetingRoomModels.States.Room;
using Dcb.MeetingRoomModels.States.Room.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.Room;

public record DeactivateRoom : ICommandWithHandler<DeactivateRoom>
{
    [Required]
    public Guid RoomId { get; init; }

    [StringLength(500)]
    public string? Reason { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        DeactivateRoom command,
        ICommandContext context)
    {
        var tag = new RoomTag(command.RoomId);
        var state = await context.GetStateAsync<RoomProjector>(tag);
        var room = state.Payload switch
        {
            RoomState value when value.RoomId != Guid.Empty => value,
            _ => throw new CommandRejectedException($"Room {command.RoomId} not found")
        };

        RoomDeactivatedDecider.Validate(room);

        return new RoomDeactivated(command.RoomId, command.Reason, DateTime.UtcNow)
            .GetEventWithTags();
    }
}
