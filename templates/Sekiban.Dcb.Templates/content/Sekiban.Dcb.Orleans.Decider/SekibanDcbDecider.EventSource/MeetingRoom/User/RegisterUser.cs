using Dcb.MeetingRoomModels;
using Dcb.MeetingRoomModels.Events.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory.Deciders;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Commands;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.ComponentModel.DataAnnotations;
namespace Dcb.EventSource.MeetingRoom.User;

public record RegisterUser : ICommandWithHandler<RegisterUser>
{
    [Required]
    public Guid UserId { get; init; }

    [Required]
    [StringLength(200)]
    public string DisplayName { get; init; } = string.Empty;

    [Required]
    [EmailAddress]
    public string Email { get; init; } = string.Empty;

    [StringLength(200)]
    public string? Department { get; init; }

    [Range(1, 1000)]
    public int MonthlyReservationLimit { get; init; } = UserDirectoryState.DefaultMonthlyReservationLimit;

    /// <summary>
    ///     Administrators manage rooms and decide on requests. Set at the registration; no command changes it.
    /// </summary>
    public bool IsAdmin { get; init; }

    public static async Task<EventOrNone> HandleAsync(
        RegisterUser command,
        ICommandContext context)
    {
        if (command.UserId == Guid.Empty)
        {
            throw new CommandRejectedException("UserId is required.");
        }

        if (command.MonthlyReservationLimit <= 0)
        {
            throw new CommandRejectedException("Monthly reservation limit must be greater than zero.");
        }

        var tag = new UserTag(command.UserId);
        var state = await context.GetStateAsync<UserDirectoryProjector>(tag);
        var empty = (state.Payload as UserDirectoryState ?? UserDirectoryState.Empty) switch
        {
            UserDirectoryState.UserDirectoryEmpty value => value,
            UserDirectoryState.UserDirectoryActive or UserDirectoryState.UserDirectoryDeactivated =>
                throw new CommandRejectedException($"User {command.UserId} is already registered.")
        };

        return empty.Register(
            command.UserId,
            command.DisplayName,
            command.Email,
            command.Department,
            DateTime.UtcNow,
            command.MonthlyReservationLimit,
            command.IsAdmin)
            .GetEventWithTags();
    }
}
