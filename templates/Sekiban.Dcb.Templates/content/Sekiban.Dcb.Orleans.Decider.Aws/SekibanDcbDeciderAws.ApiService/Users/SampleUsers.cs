using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb;
using Sekiban.Dcb.Tags;

namespace SekibanDcbDeciderAws.ApiService.Users;

/// <summary>
///     Registers sample users, so that there is somebody to choose on the pages. Used in Development only.
/// </summary>
public sealed class SampleUsers(IServiceScopeFactory scopes, ILogger<SampleUsers> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    // Fixed IDs: a restart finds the users that the first start registered.
    public static IReadOnlyList<RegisterUser> All { get; } =
    [
        new() { UserId = new Guid("0193f000-0000-7000-8000-000000000001"), DisplayName = "Admin User", Email = "admin@example.com", IsAdmin = true },
        new() { UserId = new Guid("0193f000-0000-7000-8000-000000000002"), DisplayName = "Sample User 1", Email = "user1@example.com" },
        new() { UserId = new Guid("0193f000-0000-7000-8000-000000000003"), DisplayName = "Sample User 2", Email = "user2@example.com" }
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await RegisterAsync(scope.ServiceProvider.GetRequiredService<ISekibanExecutor>());
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Orleans and the database may need a moment after the start.
                logger.LogInformation("The sample users are not registered yet, trying again: {Message}", ex.Message);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }
    }

    public static async Task RegisterAsync(ISekibanExecutor executor)
    {
        foreach (var user in All)
        {
            var state = await executor.GetTagStateAsync(
                new TagStateId(new UserTag(user.UserId), nameof(UserDirectoryProjector)));
            if (state.Payload is not (UserDirectoryState.UserDirectoryActive or UserDirectoryState.UserDirectoryDeactivated))
            {
                await executor.ExecuteAsync(user);
            }
        }
    }
}
