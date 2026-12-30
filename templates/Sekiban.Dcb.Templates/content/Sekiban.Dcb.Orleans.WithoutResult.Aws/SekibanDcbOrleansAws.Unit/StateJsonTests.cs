using System.Text.Json;
using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult;
using NUnit.Framework;

namespace SekibanDcbOrleansAws.Unit;

/// <summary>
///     The stored JSON of the states does not depend on whether their type is closed. The literals were written by the
///     code before the types were closed.
/// </summary>
public class StateJsonTests
{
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
