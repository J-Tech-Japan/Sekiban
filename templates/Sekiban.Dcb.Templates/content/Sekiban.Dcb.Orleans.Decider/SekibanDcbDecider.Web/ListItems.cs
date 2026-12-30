namespace SekibanDcbOrleans.Web;

public record ClassRoomItem(Guid ClassRoomId, string Name, int MaxStudents, int EnrolledCount, bool IsFull, int RemainingCapacity);

public record EnrollmentItem(Guid StudentId, string StudentName, Guid ClassRoomId, string ClassRoomName);
