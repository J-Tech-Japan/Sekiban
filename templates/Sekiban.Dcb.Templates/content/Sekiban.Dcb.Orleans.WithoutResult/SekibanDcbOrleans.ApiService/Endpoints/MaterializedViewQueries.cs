using System.Data.Common;
//#if (sqlserver)
using System.Text.Json;
//#endif
using Dapper;
using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dcb.Domain.WithoutResult.Student;

namespace SekibanDcbOrleans.ApiService.Endpoints;

/// <summary>
///     The queries on the tables of <see cref="ClassRoomEnrollmentMvV1" />. Names are ordered by character code, and
///     equal names by id, so pages never overlap.
/// </summary>
//#if (sqlserver)
/// <remarks>SQL Server orders the bytes of a uniqueidentifier in its own way. As text the order is that of .NET.</remarks>
//#endif
public static class MaterializedViewQueries
{
    public static async Task<List<StudentState>> ListStudentsAsync(
        this DbConnection connection, string studentsTable, string enrollmentsTable, int limit, int offset,
        CancellationToken cancellationToken)
    {
        var students = (await connection.QueryAsync<StudentMvRow>(new CommandDefinition(
            $"""
             SELECT student_id, name, max_class_count, enrolled_count,
                    _last_sortable_unique_id, _last_applied_at
             FROM {studentsTable}
             //#if (sqlserver)
             ORDER BY name, CONVERT(CHAR(36), student_id)
             //#else
             ORDER BY name, student_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            new { Limit = limit, Offset = offset },
            cancellationToken: cancellationToken))).ToList();

        var ids = students.Select(student => student.StudentId).ToArray();
        var enrollments = (await connection.QueryAsync<EnrollmentMvRow>(new CommandDefinition(
                $"""
                 SELECT student_id, class_room_id
                 FROM {enrollmentsTable}
                 //#if (sqlserver)
                 WHERE student_id IN (SELECT CAST(value AS UNIQUEIDENTIFIER) FROM OPENJSON(@Ids))
                 //#else
                 WHERE student_id = ANY(@Ids)
                 //#endif
                 ORDER BY _last_sortable_unique_id;
                 """,
                //#if (sqlserver)
                new { Ids = JsonSerializer.Serialize(ids) },
                //#else
                new { Ids = ids },
                //#endif
                cancellationToken: cancellationToken)))
            .ToLookup(row => row.StudentId, row => row.ClassRoomId);

        return students
            .Select(student => new StudentState(
                student.StudentId, student.Name, student.MaxClassCount, enrollments[student.StudentId].ToList()))
            .ToList();
    }

    public static async Task<List<ClassRoomItem>> ListClassRoomsAsync(
        this DbConnection connection, string classRoomsTable, int limit, int offset, CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<ClassRoomMvRow>(new CommandDefinition(
            $"""
             SELECT class_room_id, name, max_students, enrolled_count,
                    _last_sortable_unique_id, _last_applied_at
             FROM {classRoomsTable}
             //#if (sqlserver)
             ORDER BY name, CONVERT(CHAR(36), class_room_id)
             //#else
             ORDER BY name, class_room_id
             //#endif
             OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
             """,
            new { Limit = limit, Offset = offset },
            cancellationToken: cancellationToken));

        return rows
            .Select(row => new ClassRoomItem
            {
                ClassRoomId = row.ClassRoomId,
                Name = row.Name,
                MaxStudents = row.MaxStudents,
                EnrolledCount = row.EnrolledCount,
                IsFull = row.EnrolledCount >= row.MaxStudents,
                RemainingCapacity = Math.Max(0, row.MaxStudents - row.EnrolledCount)
            })
            .ToList();
    }

    /// <summary>The newest enrollment first.</summary>
    public static async Task<List<EnrollmentMvRow>> ListEnrollmentsAsync(
        this DbConnection connection, string enrollmentsTable, Guid? classRoomId, Guid? studentId,
        CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        if (classRoomId is not null)
        {
            filters.Add("class_room_id = @ClassRoomId");
        }

        if (studentId is not null)
        {
            filters.Add("student_id = @StudentId");
        }

        return (await connection.QueryAsync<EnrollmentMvRow>(new CommandDefinition(
            $"""
             SELECT student_id, class_room_id, enrolled_at, _last_sortable_unique_id
             FROM {enrollmentsTable}
             {(filters.Count > 0 ? "WHERE " + string.Join(" AND ", filters) : "")}
             ORDER BY _last_sortable_unique_id DESC;
             """,
            new { ClassRoomId = classRoomId, StudentId = studentId },
            cancellationToken: cancellationToken))).ToList();
    }
}
