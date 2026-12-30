using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.MeetingRoom.User;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb;
using SekibanDcbDeciderAws.ApiService.Users;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class UserDirectoryEndpoints
{
    public static void MapUserDirectoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/users")
            .WithTags("MeetingRoom - Users");

        group.MapGet("/", GetUserDirectoryListAsync)
            .WithName("GetUserDirectoryList");

        // Needs no acting user: the first user, and the first administrator, must come from somewhere.
        group.MapPost("/", RegisterUserAsync)
            .WithName("RegisterUser");

        group.MapPost("/{userId:guid}/monthly-limit", UpdateUserMonthlyLimitAsync)
            .WithName("UpdateUserMonthlyLimit");
    }

    private static async Task<IResult> GetUserDirectoryListAsync(
        [FromQuery] bool? activeOnly,
        [FromQuery] string? waitForSortableUniqueId,
        [FromQuery] int? pageNumber,
        [FromQuery] int? pageSize,
        [FromServices] ViewReader views,
        [FromServices] UserDirectoryMvV1 projector,
        CancellationToken cancellationToken)
    {
        await using var view = await views.OpenAsync(projector, waitForSortableUniqueId, cancellationToken);
        return Results.Ok(await view.ListUsersAsync(activeOnly ?? false, Paging.From(pageNumber, pageSize), cancellationToken));
    }

    private static async Task<IResult> RegisterUserAsync(
        [FromBody] RegisterUserRequest request,
        [FromServices] ISekibanExecutor executor)
    {
        var command = new RegisterUser
        {
            UserId = Guid.CreateVersion7(),
            DisplayName = request.DisplayName,
            Email = request.Email,
            Department = request.Department,
            IsAdmin = request.IsAdmin
        };
        var result = await executor.ExecuteAsync(command);
        return Results.Ok(new
        {
            success = true,
            userId = command.UserId,
            sortableUniqueId = result.SortableUniqueId
        });
    }

    private static async Task<IResult> UpdateUserMonthlyLimitAsync(
        Guid userId,
        Administrator _,
        [FromBody] UpdateMonthlyReservationLimitRequest request,
        [FromServices] ISekibanExecutor executor)
    {
        if (request.MonthlyReservationLimit <= 0)
        {
            return Results.BadRequest("Monthly reservation limit must be greater than zero.");
        }

        var result = await executor.ExecuteAsync(new UpdateUserMonthlyReservationLimit
        {
            UserId = userId,
            MonthlyReservationLimit = request.MonthlyReservationLimit
        });

        return Results.Ok(new
        {
            success = true,
            userId,
            monthlyReservationLimit = request.MonthlyReservationLimit,
            sortableUniqueId = result.SortableUniqueId
        });
    }
}

public record UpdateMonthlyReservationLimitRequest(int MonthlyReservationLimit);

public record RegisterUserRequest(string DisplayName, string Email, string? Department = null, bool IsAdmin = false);
