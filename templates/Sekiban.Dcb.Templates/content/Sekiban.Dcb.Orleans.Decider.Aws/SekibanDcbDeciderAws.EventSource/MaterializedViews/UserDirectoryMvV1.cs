using Dcb.MeetingRoomModels.Events.UserDirectory;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;

namespace Dcb.EventSource.MaterializedViews;

/// <summary>
///     The users. The updates follow the deciders: each one names the state that the event applies to.
///     Names are ordered by character code.
/// </summary>
public sealed class UserDirectoryMvV1 : IMaterializedViewProjector
{
    public const string UsersLogicalTable = "users";

    public string ViewName => "UserDirectory";
    public int ViewVersion => 1;

    public MvTable Users { get; private set; } = default!;

    public async Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
    {
        Users = ctx.RegisterTable(UsersLogicalTable);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {Users.PhysicalName} (
                 user_id UUID PRIMARY KEY,
                 display_name TEXT COLLATE "C" NOT NULL,
                 email TEXT NOT NULL,
                 department TEXT NULL,
                 is_admin BOOLEAN NOT NULL,
                 is_active BOOLEAN NOT NULL,
                 registered_at TIMESTAMPTZ NOT NULL,
                 monthly_reservation_limit INT NOT NULL,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
        Event ev,
        IMvApplyContext ctx,
        CancellationToken cancellationToken = default)
    {
        var position = ctx.CurrentSortableUniqueId;
        return Task.FromResult<IReadOnlyList<MvSqlStatement>>(ev.Payload switch
        {
            UserRegistered registered => [Apply(registered, position)],
            UserProfileUpdated updated => [Apply(updated, position)],
            UserDeactivated deactivated => [SetActive(deactivated.UserId, false, position)],
            UserReactivated reactivated => [SetActive(reactivated.UserId, true, position)],
            _ => []
        });
    }

    private MvSqlStatement Apply(UserRegistered registered, string position) =>
        new(
            $"""
             INSERT INTO {Users.PhysicalName}
                 (user_id, display_name, email, department, is_admin, is_active, registered_at,
                  monthly_reservation_limit, _last_sortable_unique_id)
             VALUES
                 (@UserId, @DisplayName, @Email, @Department, @IsAdmin, TRUE, @RegisteredAt,
                  @MonthlyReservationLimit, @Position)
             ON CONFLICT (user_id) DO NOTHING;
             """,
            new
            {
                registered.UserId, registered.DisplayName, registered.Email, registered.Department, registered.IsAdmin,
                RegisteredAt = MvTime.Utc(registered.RegisteredAt), registered.MonthlyReservationLimit,
                Position = position
            });

    private MvSqlStatement Apply(UserProfileUpdated updated, string position) =>
        new(
            $"""
             UPDATE {Users.PhysicalName}
             SET display_name = @DisplayName, email = @Email, department = @Department,
                 monthly_reservation_limit = @MonthlyReservationLimit, _last_sortable_unique_id = @Position
             WHERE user_id = @UserId AND is_active AND _last_sortable_unique_id < @Position;
             """,
            new
            {
                updated.UserId, updated.DisplayName, updated.Email, updated.Department,
                updated.MonthlyReservationLimit, Position = position
            });

    private MvSqlStatement SetActive(Guid userId, bool isActive, string position) =>
        new(
            $"""
             UPDATE {Users.PhysicalName}
             SET is_active = @IsActive, _last_sortable_unique_id = @Position
             WHERE user_id = @UserId AND is_active <> @IsActive AND _last_sortable_unique_id < @Position;
             """,
            new { UserId = userId, IsActive = isActive, Position = position });
}
