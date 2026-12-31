using Dapper;
using Dcb.EventSource.MaterializedViews;

namespace SekibanDcbDecider.ApiService.Views;

public sealed record UserListItem
{
    public Guid UserId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string? Department { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsActive { get; init; }
    public DateTime RegisteredAt { get; init; }
    public int MonthlyReservationLimit { get; init; }
}

/// <summary>The list of the users, read from <see cref="UserDirectoryMvV1" />.</summary>
public static class UserQueries
{
    public static async Task<IReadOnlyList<UserListItem>> ListUsersAsync(
        this OpenView view, bool activeOnly, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<UserListItem>(new CommandDefinition(
            $"""
             SELECT user_id, display_name, email, department, is_admin, is_active, registered_at,
                    monthly_reservation_limit
             FROM {view.Table(UserDirectoryMvV1.UsersLogicalTable)}
             {(activeOnly ? "WHERE is_active = @IsActive" : "")}
             //#if (sqlserver)
             ORDER BY display_name, CONVERT(CHAR(36), user_id)
             //#else
             ORDER BY display_name, user_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            new { IsActive = true, paging.Limit, paging.Offset },
            cancellationToken: cancellationToken))).AsList();
}
