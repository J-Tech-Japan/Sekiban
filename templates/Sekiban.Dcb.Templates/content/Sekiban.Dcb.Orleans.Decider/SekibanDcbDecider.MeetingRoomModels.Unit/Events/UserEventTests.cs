using Dcb.MeetingRoomModels.Events.UserDirectory;
using Dcb.MeetingRoomModels.States.UserDirectory;
using Dcb.MeetingRoomModels.Tags;

namespace SekibanDcbOrleans.MeetingRoomModels.Unit.Events;

public class UserEventTests
{
    #region UserDirectory Events

    [Fact]
    public void UserRegistered_Should_Create_With_Properties()
    {
        var userId = Guid.NewGuid();
        var registeredAt = DateTime.UtcNow;
        var ev = new UserRegistered(userId, "John Doe", "john@example.com", "Engineering", registeredAt);

        Assert.Equal(userId, ev.UserId);
        Assert.Equal("John Doe", ev.DisplayName);
        Assert.Equal("john@example.com", ev.Email);
        Assert.Equal("Engineering", ev.Department);
        Assert.Equal(registeredAt, ev.RegisteredAt);
        Assert.Equal(UserDirectoryState.DefaultMonthlyReservationLimit, ev.MonthlyReservationLimit);
    }

    [Fact]
    public void UserRegistered_GetEventWithTags_Should_Return_UserTag()
    {
        var userId = Guid.NewGuid();
        var ev = new UserRegistered(userId, "John Doe", "john@example.com", null, DateTime.UtcNow);

        var eventWithTags = ev.GetEventWithTags();

        Assert.Equal(ev, eventWithTags.Event);
        Assert.Single(eventWithTags.Tags);
        Assert.Contains(eventWithTags.Tags, t => t is UserTag tag && tag.UserId == userId);
    }

    [Fact]
    public void UserProfileUpdated_Should_Create_With_Properties()
    {
        var userId = Guid.NewGuid();
        var ev = new UserProfileUpdated(userId, "Jane Doe", "jane@example.com", "Sales");

        Assert.Equal(userId, ev.UserId);
        Assert.Equal("Jane Doe", ev.DisplayName);
        Assert.Equal("jane@example.com", ev.Email);
        Assert.Equal("Sales", ev.Department);
        Assert.Equal(UserDirectoryState.DefaultMonthlyReservationLimit, ev.MonthlyReservationLimit);
    }

    [Fact]
    public void UserProfileUpdated_GetEventWithTags_Should_Return_UserTag()
    {
        var userId = Guid.NewGuid();
        var ev = new UserProfileUpdated(userId, "Jane Doe", "jane@example.com", "Sales");

        var eventWithTags = ev.GetEventWithTags();

        Assert.Single(eventWithTags.Tags);
        Assert.Contains(eventWithTags.Tags, t => t is UserTag tag && tag.UserId == userId);
    }

    [Fact]
    public void UserDeactivated_Should_Create_With_Properties()
    {
        var userId = Guid.NewGuid();
        var deactivatedAt = DateTime.UtcNow;
        var ev = new UserDeactivated(userId, "Left company", deactivatedAt);

        Assert.Equal(userId, ev.UserId);
        Assert.Equal("Left company", ev.Reason);
        Assert.Equal(deactivatedAt, ev.DeactivatedAt);
    }

    [Fact]
    public void UserDeactivated_GetEventWithTags_Should_Return_UserTag()
    {
        var userId = Guid.NewGuid();
        var ev = new UserDeactivated(userId, null, DateTime.UtcNow);

        var eventWithTags = ev.GetEventWithTags();

        Assert.Single(eventWithTags.Tags);
        Assert.Contains(eventWithTags.Tags, t => t is UserTag tag && tag.UserId == userId);
    }

    [Fact]
    public void UserReactivated_Should_Create_With_Properties()
    {
        var userId = Guid.NewGuid();
        var reactivatedAt = DateTime.UtcNow;
        var ev = new UserReactivated(userId, reactivatedAt);

        Assert.Equal(userId, ev.UserId);
        Assert.Equal(reactivatedAt, ev.ReactivatedAt);
    }

    [Fact]
    public void UserReactivated_GetEventWithTags_Should_Return_UserTag()
    {
        var userId = Guid.NewGuid();
        var ev = new UserReactivated(userId, DateTime.UtcNow);

        var eventWithTags = ev.GetEventWithTags();

        Assert.Single(eventWithTags.Tags);
        Assert.Contains(eventWithTags.Tags, t => t is UserTag tag && tag.UserId == userId);
    }

    #endregion
}
