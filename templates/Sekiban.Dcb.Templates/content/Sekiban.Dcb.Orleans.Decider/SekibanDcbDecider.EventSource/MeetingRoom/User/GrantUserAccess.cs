using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess.Deciders;
using Dcb.MeetingRoomModels.States.UserDirectory;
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

        // Access is for active users. Otherwise a deactivated user could get in through a new grant.
        var user = await context.GetStateAsync<UserDirectoryProjector>(new UserTag(command.UserId));
        if (user.Payload is not UserDirectoryState.UserDirectoryActive)
        {
            throw new CommandRejectedException($"User {command.UserId} is not registered or not active.");
        }

        var tag = new UserAccessTag(command.UserId);
        var state = await context.GetStateAsync<UserAccessProjector>(tag);
        var empty = (state.Payload as UserAccessState ?? UserAccessState.Empty) switch
        {
            UserAccessState.UserAccessEmpty value => value,
            UserAccessState.UserAccessActive or UserAccessState.UserAccessDeactivated =>
                throw new CommandRejectedException($"User access already exists for {command.UserId}.")
        };

        return empty.Grant(command.UserId, command.InitialRole, DateTime.UtcNow).GetEventWithTags();
    }
}
