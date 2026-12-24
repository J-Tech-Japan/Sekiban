using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.Room;
using Dcb.MeetingRoomModels.States.Room;
using Dcb.MeetingRoomModels.States.Room.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.Room;

public record UpdateRoom : ICommandWithHandler<UpdateRoom>
{
    [Required]
    public Guid RoomId { get; init; }

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string Name { get; init; } = string.Empty;

    [Range(1, 1000)]
    public int Capacity { get; init; }

    [Required]
    [StringLength(200)]
    public string Location { get; init; } = string.Empty;

    public List<string> Equipment { get; init; } = [];

    public bool RequiresApproval { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        UpdateRoom command,
        ICommandContext context)
    {
        var tag = new RoomTag(command.RoomId);
        var state = await context.GetStateAsync<RoomProjector>(tag);
        var room = state.Payload switch
        {
            RoomState value when value.RoomId != Guid.Empty => value,
            _ => throw new CommandRejectedException($"Room {command.RoomId} not found")
        };

        RoomUpdatedDecider.Validate(room);

        return new RoomUpdated(
            command.RoomId,
            command.Name,
            command.Capacity,
            command.Location,
            command.Equipment,
            command.RequiresApproval)
            .GetEventWithTags();
    }
}
