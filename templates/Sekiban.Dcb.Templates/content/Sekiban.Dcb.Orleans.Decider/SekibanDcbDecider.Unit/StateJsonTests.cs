using System.Text.Json;
using Dcb.EventSource;
using Dcb.ImmutableModels.States.ClassRoom;
using Dcb.MeetingRoomModels.States.ApprovalRequest;
using Dcb.MeetingRoomModels.States.Reservation;
using Dcb.MeetingRoomModels.States.UserAccess;
using Dcb.MeetingRoomModels.States.UserDirectory;
using NUnit.Framework;

namespace SekibanDcbOrleans.Unit;

/// <summary>
///     The stored JSON of the states does not depend on whether their type is closed. The literals were written by the
///     code before the types were closed.
/// </summary>
public class StateJsonTests
{
    [Test]
    public void ReservationState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<ReservationState>(
            """
            {"$type":"ReservationHeld","reservationId":"11111111-1111-1111-1111-111111111111","roomId":"22222222-2222-2222-2222-222222222222","organizerId":"33333333-3333-3333-3333-333333333333","organizerName":"Aoi","startTime":"2026-12-01T09:00:00Z","endTime":"2026-12-01T10:00:00Z","purpose":"Review","selectedEquipment":["Projector"],"requiresApproval":true,"approvalRequestId":"11111111-1111-1111-1111-111111111111","approvalRequestComment":"Please"}
            """);

    [Test]
    public void ApprovalRequestState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<ApprovalRequestState>(
            """
            {"$type":"ApprovalRequestPending","approvalRequestId":"11111111-1111-1111-1111-111111111111","reservationId":"22222222-2222-2222-2222-222222222222","roomId":"33333333-3333-3333-3333-333333333333","requesterId":"11111111-1111-1111-1111-111111111111","approverIds":["22222222-2222-2222-2222-222222222222"],"requestedAt":"2026-12-01T09:00:00Z","requestComment":"Please"}
            """);

    [Test]
    public void UserAccessState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<UserAccessState>(
            """
            {"$type":"UserAccessActive","userId":"11111111-1111-1111-1111-111111111111","roles":["User"],"grantedAt":"2026-12-01T09:00:00Z"}
            """);

    [Test]
    public void UserDirectoryState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<UserDirectoryState>(
            """
            {"$type":"UserDirectoryActive","userId":"11111111-1111-1111-1111-111111111111","displayName":"Aoi","email":"aoi@example.com","department":null,"registeredAt":"2026-12-01T09:00:00Z","monthlyReservationLimit":5}
            """);

    [Test]
    public void AvailableClassRoomState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<AvailableClassRoomState>(
            """
            {"classRoomId":"11111111-1111-1111-1111-111111111111","name":"Math","maxStudents":3,"enrolledStudentIds":["22222222-2222-2222-2222-222222222222"]}
            """);

    [Test]
    public void FilledClassRoomState_ReadsAndWritesTheSameJson() =>
        AssertRoundTrip<FilledClassRoomState>(
            """
            {"classRoomId":"11111111-1111-1111-1111-111111111111","name":"Art","enrolledStudentIds":["22222222-2222-2222-2222-222222222222"],"isFull":true}
            """);

    private static void AssertRoundTrip<T>(string json)
    {
        var options = DomainType.GetDomainTypes().JsonSerializerOptions;
        var state = JsonSerializer.Deserialize<T>(json, options);
        Assert.That(JsonSerializer.Serialize(state, options), Is.EqualTo(json));
    }
}
