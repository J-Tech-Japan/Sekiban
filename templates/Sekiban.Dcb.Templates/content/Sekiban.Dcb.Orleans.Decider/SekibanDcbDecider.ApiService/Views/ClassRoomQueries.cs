using Dapper;
using Dcb.EventSource.MaterializedViews;

namespace SekibanDcbDecider.ApiService.Views;

public sealed record ClassRoomListItem
{
    public Guid ClassRoomId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int MaxStudents { get; init; }
    public int EnrolledCount { get; init; }
    public bool IsFull => EnrolledCount >= MaxStudents;
    public int RemainingCapacity => Math.Max(0, MaxStudents - EnrolledCount);
}

public sealed record StudentListItem
{
    public Guid StudentId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int MaxClassCount { get; init; }
    public IReadOnlyList<Guid> EnrolledClassRoomIds { get; init; } = [];
}

public sealed record EnrollmentListItem
{
    public Guid StudentId { get; init; }
    public string StudentName { get; init; } = string.Empty;
    public Guid ClassRoomId { get; init; }
    public string ClassRoomName { get; init; } = string.Empty;
}

/// <summary>The lists of classrooms, students and enrollments, read from <see cref="ClassRoomEnrollmentMvV1" />.</summary>
//#if (sqlserver)
/// <remarks>SQL Server orders the bytes of a uniqueidentifier in its own way. As text the order is that of .NET.</remarks>
//#endif
public static class ClassRoomQueries
{
    public static async Task<IReadOnlyList<ClassRoomListItem>> ListClassRoomsAsync(
        this OpenView view, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<ClassRoomListItem>(new CommandDefinition(
            $"""
             SELECT class_room_id, name, max_students, enrolled_count
             FROM {view.Table(ClassRoomEnrollmentMvV1.ClassRoomsLogicalTable)}
             //#if (sqlserver)
             ORDER BY name, CONVERT(CHAR(36), class_room_id)
             //#else
             ORDER BY name, class_room_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            paging,
            cancellationToken: cancellationToken))).AsList();

    public static async Task<IReadOnlyList<StudentListItem>> ListStudentsAsync(
        this OpenView view, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<StudentListItem>(new CommandDefinition(
            $"""
             SELECT s.student_id, s.name, s.max_class_count,
             //#if (sqlserver)
                    (SELECT CONCAT('[', STRING_AGG(CAST(CONCAT('"', e.class_room_id, '"') AS NVARCHAR(MAX)), ',')
                                        WITHIN GROUP (ORDER BY e._last_sortable_unique_id), ']')
                     FROM {view.Table(ClassRoomEnrollmentMvV1.EnrollmentsLogicalTable)} e
                     WHERE e.student_id = s.student_id) AS enrolled_class_room_ids
             //#else
                    ARRAY(SELECT e.class_room_id
                          FROM {view.Table(ClassRoomEnrollmentMvV1.EnrollmentsLogicalTable)} e
                          WHERE e.student_id = s.student_id
                          ORDER BY e._last_sortable_unique_id) AS enrolled_class_room_ids
             //#endif
             FROM {view.Table(ClassRoomEnrollmentMvV1.StudentsLogicalTable)} s
             //#if (sqlserver)
             ORDER BY s.name, CONVERT(CHAR(36), s.student_id)
             //#else
             ORDER BY s.name, s.student_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            paging,
            cancellationToken: cancellationToken))).AsList();

    public static async Task<IReadOnlyList<EnrollmentListItem>> ListEnrollmentsAsync(
        this OpenView view, Guid? classRoomId, Guid? studentId, Paging paging, CancellationToken cancellationToken) =>
        (await view.Connection.QueryAsync<EnrollmentListItem>(new CommandDefinition(
            $"""
             SELECT e.student_id, s.name AS student_name, e.class_room_id, c.name AS class_room_name
             FROM {view.Table(ClassRoomEnrollmentMvV1.EnrollmentsLogicalTable)} e
             JOIN {view.Table(ClassRoomEnrollmentMvV1.StudentsLogicalTable)} s ON s.student_id = e.student_id
             JOIN {view.Table(ClassRoomEnrollmentMvV1.ClassRoomsLogicalTable)} c ON c.class_room_id = e.class_room_id
             //#if (sqlserver)
             WHERE (@ClassRoomId IS NULL OR e.class_room_id = @ClassRoomId)
               AND (@StudentId IS NULL OR e.student_id = @StudentId)
             //#else
             WHERE (@ClassRoomId::uuid IS NULL OR e.class_room_id = @ClassRoomId)
               AND (@StudentId::uuid IS NULL OR e.student_id = @StudentId)
             //#endif
             ORDER BY e._last_sortable_unique_id DESC, e.student_id, e.class_room_id
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            new { ClassRoomId = classRoomId, StudentId = studentId, paging.Limit, paging.Offset },
            cancellationToken: cancellationToken))).AsList();
}
