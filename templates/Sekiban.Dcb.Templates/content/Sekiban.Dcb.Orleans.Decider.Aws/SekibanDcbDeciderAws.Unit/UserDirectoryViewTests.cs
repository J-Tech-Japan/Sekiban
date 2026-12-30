using Dcb.EventSource.MaterializedViews;
using Dcb.EventSource.MeetingRoom.User;
using Dcb.MeetingRoomModels.Events.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory;
using NUnit.Framework;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using SekibanDcbDeciderAws.ApiService.Views;
using static SekibanDcbDeciderAws.Unit.TransitionTable;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>The row of a user must say the same as the state, for every event in every state.</summary>
[Category("Docker")]
public class UserDirectoryViewTests
{
    private static readonly Paging All = new(10_000, 0);
    private static readonly DateTime Now = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task UserRowIsTheUserState()
    {
        var histories = Histories("userEvents", () => Events(Guid.CreateVersion7()));
        await using var view = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        var expected = histories
            .Select(history => ToListItem(Fold(history.Events, UserDirectoryProjector.Project)))
            .OfType<UserListItem>()
            .OrderBy(item => item.UserId)
            .ToList();
        Assert.That(expected, Has.Count.EqualTo(histories.Count(history => history.Next != "Empty")));

        Assert.That(await RowsAsync(view), Is.EqualTo(expected));
        await view.ApplyEverythingAgainAsync();
        Assert.That(await RowsAsync(view), Is.EqualTo(expected));
        await using var rebuilt = await ViewUnderTest<UserDirectoryMvV1>.BuildAsync(histories.SelectMany(history => history.Events));
        Assert.That(await RowsAsync(rebuilt), Is.EqualTo(expected));

        await using var open = await view.OpenAsync();
        Assert.That((await open.ListUsersAsync(true, All, default)).Select(item => item.UserId),
            Is.EquivalentTo(expected.Where(item => item.IsActive).Select(item => item.UserId)));
    }

    private static async Task<List<UserListItem>> RowsAsync(ViewUnderTest<UserDirectoryMvV1> view)
    {
        await using var open = await view.OpenAsync();
        return (await open.ListUsersAsync(false, All, default)).OrderBy(item => item.UserId).ToList();
    }

    private static Dictionary<string, IEventPayload> Events(Guid userId) => new()
    {
        ["UserRegistered"] = new UserRegistered(userId, "Alice", "alice@example.com", "Sales", Now, 9, true),
        ["UserProfileUpdated"] = new UserProfileUpdated(userId, "Bob", "bob@example.com", null, 7),
        ["UserDeactivated"] = new UserDeactivated(userId, "Left", Now),
        ["UserReactivated"] = new UserReactivated(userId, Now)
    };

    private static UserListItem? ToListItem(ITagStatePayload state) => state switch
    {
        UserDirectoryState.UserDirectoryActive s => new UserListItem
        {
            UserId = s.UserId, DisplayName = s.DisplayName, Email = s.Email, Department = s.Department, IsAdmin = s.IsAdmin,
            IsActive = true, RegisteredAt = s.RegisteredAt, MonthlyReservationLimit = s.MonthlyReservationLimit
        },
        UserDirectoryState.UserDirectoryDeactivated s => new UserListItem
        {
            UserId = s.UserId, DisplayName = s.DisplayName, Email = s.Email, Department = s.Department, IsAdmin = s.IsAdmin,
            IsActive = false, RegisteredAt = s.RegisteredAt, MonthlyReservationLimit = s.MonthlyReservationLimit
        },
        _ => null
    };
}
