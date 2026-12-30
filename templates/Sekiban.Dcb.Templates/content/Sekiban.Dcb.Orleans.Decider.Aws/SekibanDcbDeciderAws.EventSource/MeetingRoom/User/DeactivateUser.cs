using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

/// <summary>
///     Deactivates a user and takes away the access, in one command, so that the two never disagree.
///     The correction is <see cref="ReactivateUser" />.
/// </summary>
public record DeactivateUser : ICommandWithHandler<DeactivateUser>
{
    [Required]
    public Guid UserId { get; init; }

    [StringLength(500)]
    public string? Reason { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        DeactivateUser command,
        ICommandContext context)
    {
        var user = await context.GetStateAsync<UserDirectoryProjector>(new UserTag(command.UserId));
        if (user.Payload is not UserDirectoryState.UserDirectoryActive active)
        {
            throw new CommandRejectedException($"User {command.UserId} is not active.");
        }

        return active.Deactivate(command.Reason, DateTime.UtcNow).GetEventWithTags();
    }
}
