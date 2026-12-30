using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Mvc;

namespace SekibanDcbOrleans.Web;

/// <summary>
///     The user in whose name the pages send commands.
///     This is NOT authentication. The cookie holds the ID of the user chosen on the page, and nothing proves
///     that the visitor is that user. To add a login, take the ID from the authenticated principal here.
/// </summary>
public sealed class ActingUser
{
    private const string Cookie = "acting_user";

    /// <summary>Read from the cookie when a page is requested, and handed over to the interactive components.</summary>
    [PersistentState]
    public Guid? UserId { get; set; }

    public void Read(HttpContext context) =>
        UserId = Guid.TryParse(context.Request.Cookies[Cookie], out var userId) ? userId : null;

    /// <summary>The API takes the organizer, the approver and the administrator from this user.</summary>
    public void AddTo(HttpRequestMessage request)
    {
        if (UserId is { } userId)
        {
            request.Headers.Add("X-Acting-User", userId.ToString());
        }
    }

    /// <summary>The selector posts a form, because an interactive component cannot set an httpOnly cookie.</summary>
    public static void MapEndpoint(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/acting-user", (HttpContext context, [FromForm] string? userId, [FromForm] string? returnUrl) =>
        {
            if (Guid.TryParse(userId, out var id))
            {
                context.Response.Cookies.Append(Cookie, id.ToString(), new CookieOptions
                {
                    HttpOnly = true,
                    Secure = context.Request.IsHttps,
                    SameSite = SameSiteMode.Lax,
                    MaxAge = TimeSpan.FromDays(365)
                });
            }
            else
            {
                context.Response.Cookies.Delete(Cookie);
            }

            return Results.LocalRedirect("~/" + returnUrl?.TrimStart('/', '\\'));
        });
}
