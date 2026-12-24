using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

public record GrantUserAccess : ICommandWithHandler<GrantUserAccess>
{
    [Required]
    public Guid UserId { get; init; }

    [Required]
    [StringLength(100)]
    public string InitialRole { get; init; } = string.Empty;

    public static async Task<EventOrNone> HandleAsync(
        GrantUserAccess command,
        ICommandContext context)
    {
        if (command.UserId == Guid.Empty)
        {
            throw new CommandRejectedException("UserId is required.");
        }

        if (string.IsNullOrWhiteSpace(command.InitialRole))
        {
            throw new CommandRejectedException("Initial role is required.");
        }

        var tag = new UserAccessTag(command.UserId);
        var state = await context.GetStateAsync<UserAccessProjector>(tag);
        var empty = state.Payload switch
        {
            EmptyTagStatePayload => new UserAccessState.UserAccessEmpty(),
            UserAccessState.UserAccessEmpty value => value,
            _ => throw new CommandRejectedException($"User access already exists for {command.UserId}.")
        };

        UserAccessGrantedDecider.Validate(empty);

        return new UserAccessGranted(command.UserId, command.InitialRole, DateTime.UtcNow).GetEventWithTags();
    }
}
