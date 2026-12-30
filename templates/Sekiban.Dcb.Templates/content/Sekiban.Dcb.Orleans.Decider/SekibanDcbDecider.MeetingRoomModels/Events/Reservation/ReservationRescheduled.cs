using Dcb.MeetingRoomModels.Tags;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
namespace Dcb.MeetingRoomModels.Events.Reservation;

public record ReservationRescheduled(
    Guid ReservationId,
    Guid RoomId,
    Guid OrganizerId,
    DateTime PreviousStartTime,
    DateTime PreviousEndTime,
    DateTime StartTime,
    DateTime EndTime,
    string Purpose,
    DateTime RescheduledAt) : IEventPayload
{
    public EventPayloadWithTags GetEventWithTags()
    {
        var tags = new List<ITag>
        {
            new ReservationTag(ReservationId),
            new RoomReservationTag(RoomId)
        };

        // The days that the reservation leaves need the event as much as the days it moves to
        tags.AddRange(RoomDailyActivityTag.CreateTagsForTimeRange(RoomId, PreviousStartTime, PreviousEndTime)
            .Union(RoomDailyActivityTag.CreateTagsForTimeRange(RoomId, StartTime, EndTime)));

        return new EventPayloadWithTags(this, tags);
    }
}
