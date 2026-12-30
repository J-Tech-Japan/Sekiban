using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess.Deciders;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

/// <summary>
///     Undoes <see cref="DeactivateUser" />. The profile, the access and the roles are as before.
/// </summary>
public record ReactivateUser : ICommandWithHandler<ReactivateUser>
{
    [Required]
    public Guid UserId { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        ReactivateUser command,
        ICommandContext context)
    {
        var user = await context.GetStateAsync<UserDirectoryProjector>(new UserTag(command.UserId));
        if (user.Payload is not UserDirectoryState.UserDirectoryDeactivated deactivated)
        {
            throw new CommandRejectedException($"User {command.UserId} is not deactivated.");
        }

        var now = DateTime.UtcNow;
        var access = await context.GetStateAsync<UserAccessProjector>(new UserAccessTag(command.UserId));
        var written = await context.AppendEvent(deactivated.Reactivate(now).GetEventWithTags());
        if (access.Payload is UserAccessState.UserAccessDeactivated userAccess)
        {
            await context.AppendEvent(userAccess.Reactivate(now).GetEventWithTags());
        }

        return written;
    }
}
