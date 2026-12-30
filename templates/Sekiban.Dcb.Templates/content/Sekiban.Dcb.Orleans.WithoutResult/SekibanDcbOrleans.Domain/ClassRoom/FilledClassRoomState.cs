using Orleans;
namespace Dcb.Domain.WithoutResult.ClassRoom;

public record FilledClassRoomState(Guid ClassRoomId, string Name, List<Guid> EnrolledStudentIds, bool IsFull)
    : ClassRoomState
{
}
