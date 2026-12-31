namespace SekibanDcbOrleans.Web;

/// <summary>
///     The users to choose from, shared by the selector and the pages of one browser tab. Hiding a button for
///     somebody only keeps the pages clear: the API decides what the acting user may do.
/// </summary>
public sealed class UserDirectory(ActingUser actingUser) : IDisposable
{
    private volatile bool closed;

    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(15);

    public event Action? Changed;

    public UserItem[]? Users { get; private set; }

    public UserItem? Current => Users?.FirstOrDefault(user => user.UserId == actingUser.UserId);

    public bool IsAdmin => Current?.IsAdmin == true;

    /// <summary>The API answers only after its views are ready, so this keeps trying while it starts.</summary>
    public async Task LoadAsync(MeetingRoomApiClient api, string? waitFor = null)
    {
        for (var delay = TimeSpan.FromSeconds(1); !closed; delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay)
        {
            try
            {
                Users = await api.GetUsersAsync(activeOnly: true, waitFor);
                Changed?.Invoke();
                return;
            }
            catch (Exception exception) when (exception is ApiException or HttpRequestException)
            {
                await Task.Delay(delay);
            }
        }
    }

    /// <summary>The browser tab was closed.</summary>
    public void Dispose() => closed = true;
}
