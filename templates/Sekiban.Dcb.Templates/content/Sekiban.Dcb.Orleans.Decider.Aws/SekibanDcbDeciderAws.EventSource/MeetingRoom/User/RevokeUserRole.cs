using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserAccess.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

/// <summary>
///     Takes a role away. This is the correction for a role that was granted by mistake.
/// </summary>
public record RevokeUserRole : ICommandWithHandler<RevokeUserRole>
{
    [Required]
    public Guid UserId { get; init; }

    [Required]
    [StringLength(100)]
    public string Role { get; init; } = string.Empty;

    public static async Task<EventOrNone> HandleAsync(
        RevokeUserRole command,
        ICommandContext context)
    {
        if (command.UserId == Guid.Empty)
        {
            throw new CommandRejectedException("UserId is required.");
        }

        if (string.IsNullOrWhiteSpace(command.Role))
        {
            throw new CommandRejectedException("Role is required.");
        }

        var tag = new UserAccessTag(command.UserId);
        if (!await context.TagExistsAsync(tag))
        {
            throw new CommandRejectedException($"User access not found for {command.UserId}.");
        }

        var state = await context.GetStateAsync<UserAccessProjector>(tag);
        var active = (state.Payload as UserAccessState ?? UserAccessState.Empty) switch
        {
            UserAccessState.UserAccessActive value => value,
            UserAccessState.UserAccessEmpty or UserAccessState.UserAccessDeactivated =>
                throw new CommandRejectedException("User access is not active.")
        };

        if (!active.HasRole(command.Role))
        {
            return EventOrNone.Empty;
        }

        return active.RevokeRole(command.Role, DateTime.UtcNow).GetEventWithTags();
    }
}
