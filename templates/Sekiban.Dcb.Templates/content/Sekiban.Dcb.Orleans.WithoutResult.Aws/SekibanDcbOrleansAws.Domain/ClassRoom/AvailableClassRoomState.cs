using Orleans;
namespace Dcb.Domain.WithoutResult.ClassRoom;

public record AvailableClassRoomState(Guid ClassRoomId, string Name, int MaxStudents, List<Guid> EnrolledStudentIds)
    : ClassRoomState
{
    public int GetRemaining() => MaxStudents - EnrolledStudentIds.Count;
}
