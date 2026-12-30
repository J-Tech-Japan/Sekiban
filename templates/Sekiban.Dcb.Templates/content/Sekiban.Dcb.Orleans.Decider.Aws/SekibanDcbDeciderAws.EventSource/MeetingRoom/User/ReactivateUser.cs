using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

/// <summary>
///     Undoes <see cref="DeactivateUser" />. The profile and the limit are as before.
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

        return deactivated.Reactivate(DateTime.UtcNow).GetEventWithTags();
    }
}
