using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;

namespace SekibanDcbDeciderAws.ApiService.Users;

/// <summary>
///     The user in whose name a request is made. An endpoint that declares a parameter of this type needs one and
///     answers 400 without it.
/// </summary>
/// <remarks>
///     This is NOT authentication: the header names a user, and nothing proves that the caller is that user.
///     To add a login, take the ID from the authenticated principal here. The rest of the application stays as it is.
/// </remarks>
public sealed record ActingUser(Guid UserId, string DisplayName, bool IsAdmin)
{
    public const string HeaderName = "X-Acting-User";

    public static async ValueTask<ActingUser?> BindAsync(HttpContext context)
    {
        if (!Guid.TryParse(context.Request.Headers[HeaderName], out var userId))
        {
            throw new BadHttpRequestException($"Choose a user first: the header {HeaderName} must contain the ID of a user.");
        }

        // The state of the tag, not the view of the users: it is up to date right after a registration.
        var executor = context.RequestServices.GetRequiredService<ISekibanExecutor>();
        var state = await executor.GetTagStateAsync(
            new TagStateId(new UserTag(userId), nameof(UserDirectoryProjector)),
            context.RequestAborted);
        return state.Payload is UserDirectoryState.UserDirectoryActive user
            ? new ActingUser(user.UserId, user.DisplayName, user.IsAdmin)
            : throw new BadHttpRequestException($"User {userId} is not registered or not active.");
    }
}

/// <summary>
///     An acting user who is an administrator. An endpoint that declares a parameter of this type answers 403 to
///     everybody else.
/// </summary>
public sealed record Administrator(Guid UserId, string DisplayName)
{
    public static async ValueTask<Administrator?> BindAsync(HttpContext context)
    {
        var user = (await ActingUser.BindAsync(context))!;
        return user.IsAdmin
            ? new Administrator(user.UserId, user.DisplayName)
            : throw new UnauthorizedAccessException("Only an administrator can do this.");
    }
}
