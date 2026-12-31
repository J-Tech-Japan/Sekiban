using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult.Enrollment;
using Dcb.Domain.WithoutResult.Student;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;

namespace Dcb.Domain.WithoutResult.MaterializedViews;

/// <summary>
///     Materialized view for classrooms, students and enrollments.
///     Mirrors the in-memory MultiProjections, but persisted into tables.
//#if (sqlserver)
///     The statements need no lock hints: the library locks the registry rows of the view before it applies an event,
///     so only one instance at a time changes these tables. Names are ordered by character code.
//#else
///     Names are ordered by character code.
//#endif
/// </summary>
public sealed class ClassRoomEnrollmentMvV1 : IMaterializedViewProjector
{
    public const string ClassRoomsLogicalTable = "classrooms";
    public const string StudentsLogicalTable = "students";
    public const string EnrollmentsLogicalTable = "enrollments";

    public string ViewName => "ClassRoomEnrollment";
    public int ViewVersion => 1;

    public MvTable ClassRooms { get; private set; } = default!;
    public MvTable Students { get; private set; } = default!;
    public MvTable Enrollments { get; private set; } = default!;

    public async Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
    {
        ClassRooms = ctx.RegisterTable(ClassRoomsLogicalTable);
        Students = ctx.RegisterTable(StudentsLogicalTable);
        Enrollments = ctx.RegisterTable(EnrollmentsLogicalTable);

        await ctx.ExecuteAsync(
            $"""
             //#if (sqlserver)
             IF OBJECT_ID(N'{ClassRooms.PhysicalName}', N'U') IS NULL
             CREATE TABLE {ClassRooms.PhysicalName} (
                 class_room_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                 name NVARCHAR(MAX) COLLATE Latin1_General_BIN2 NOT NULL,
                 max_students INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                 _last_applied_at DATETIMEOFFSET NOT NULL DEFAULT SYSUTCDATETIME()
             );
             //#else
             CREATE TABLE IF NOT EXISTS {ClassRooms.PhysicalName} (
                 class_room_id UUID PRIMARY KEY,
                 name TEXT COLLATE "C" NOT NULL,
                 max_students INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             //#if (sqlserver)
             IF OBJECT_ID(N'{Students.PhysicalName}', N'U') IS NULL
             CREATE TABLE {Students.PhysicalName} (
                 student_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                 name NVARCHAR(MAX) COLLATE Latin1_General_BIN2 NOT NULL,
                 max_class_count INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                 _last_applied_at DATETIMEOFFSET NOT NULL DEFAULT SYSUTCDATETIME()
             );
             //#else
             CREATE TABLE IF NOT EXISTS {Students.PhysicalName} (
                 student_id UUID PRIMARY KEY,
                 name TEXT COLLATE "C" NOT NULL,
                 max_class_count INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             //#if (sqlserver)
             IF OBJECT_ID(N'{Enrollments.PhysicalName}', N'U') IS NULL
             CREATE TABLE {Enrollments.PhysicalName} (
                 student_id UNIQUEIDENTIFIER NOT NULL,
                 class_room_id UNIQUEIDENTIFIER NOT NULL INDEX idx_class_room,
                 enrolled_at DATETIMEOFFSET NOT NULL DEFAULT SYSUTCDATETIME(),
                 _last_sortable_unique_id NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                 PRIMARY KEY (student_id, class_room_id)
             );
             //#else
             CREATE TABLE IF NOT EXISTS {Enrollments.PhysicalName} (
                 student_id UUID NOT NULL,
                 class_room_id UUID NOT NULL,
                 enrolled_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 PRIMARY KEY (student_id, class_room_id)
             );
             //#endif
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#if (postgres)

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {BuildIndexName(Enrollments.PhysicalName, "class_room")}
             ON {Enrollments.PhysicalName} (class_room_id);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        //#endif
    }

    public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
        Event ev,
        IMvApplyContext ctx,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MvSqlStatement>>(
            ev.Payload switch
            {
                ClassRoomCreated created => [InsertClassRoom(created, ctx.CurrentSortableUniqueId)],
                StudentCreated created => [InsertStudent(created, ctx.CurrentSortableUniqueId)],
                StudentEnrolledInClassRoom enrolled => InsertEnrollment(enrolled, ctx.CurrentSortableUniqueId),
                StudentDroppedFromClassRoom dropped => DeleteEnrollment(dropped, ctx.CurrentSortableUniqueId),
                _ => []
            });

    private MvSqlStatement InsertClassRoom(ClassRoomCreated created, string sortableUniqueId) =>
        new(
            $"""
             //#if (sqlserver)
             UPDATE {ClassRooms.PhysicalName}
             SET name = @Name,
                 max_students = @MaxStudents,
                 _last_sortable_unique_id = @SortableUniqueId,
                 _last_applied_at = SYSUTCDATETIME()
             WHERE class_room_id = @ClassRoomId
               AND _last_sortable_unique_id < @SortableUniqueId;

             INSERT INTO {ClassRooms.PhysicalName}
                 (class_room_id, name, max_students, enrolled_count, _last_sortable_unique_id)
             SELECT @ClassRoomId, @Name, @MaxStudents, 0, @SortableUniqueId
             WHERE NOT EXISTS (SELECT 1 FROM {ClassRooms.PhysicalName} WHERE class_room_id = @ClassRoomId);
             //#else
             INSERT INTO {ClassRooms.PhysicalName}
                 (class_room_id, name, max_students, enrolled_count, _last_sortable_unique_id, _last_applied_at)
             VALUES
                 (@ClassRoomId, @Name, @MaxStudents, 0, @SortableUniqueId, NOW())
             ON CONFLICT (class_room_id) DO UPDATE SET
                 name = EXCLUDED.name,
                 max_students = EXCLUDED.max_students,
                 _last_sortable_unique_id = EXCLUDED._last_sortable_unique_id,
                 _last_applied_at = EXCLUDED._last_applied_at
             WHERE {ClassRooms.PhysicalName}._last_sortable_unique_id < EXCLUDED._last_sortable_unique_id;
             //#endif
             """,
            new
            {
                created.ClassRoomId,
                created.Name,
                created.MaxStudents,
                SortableUniqueId = sortableUniqueId
            });

    private MvSqlStatement InsertStudent(StudentCreated created, string sortableUniqueId) =>
        new(
            $"""
             //#if (sqlserver)
             UPDATE {Students.PhysicalName}
             SET name = @Name,
                 max_class_count = @MaxClassCount,
                 _last_sortable_unique_id = @SortableUniqueId,
                 _last_applied_at = SYSUTCDATETIME()
             WHERE student_id = @StudentId
               AND _last_sortable_unique_id < @SortableUniqueId;

             INSERT INTO {Students.PhysicalName}
                 (student_id, name, max_class_count, enrolled_count, _last_sortable_unique_id)
             SELECT @StudentId, @Name, @MaxClassCount, 0, @SortableUniqueId
             WHERE NOT EXISTS (SELECT 1 FROM {Students.PhysicalName} WHERE student_id = @StudentId);
             //#else
             INSERT INTO {Students.PhysicalName}
                 (student_id, name, max_class_count, enrolled_count, _last_sortable_unique_id, _last_applied_at)
             VALUES
                 (@StudentId, @Name, @MaxClassCount, 0, @SortableUniqueId, NOW())
             ON CONFLICT (student_id) DO UPDATE SET
                 name = EXCLUDED.name,
                 max_class_count = EXCLUDED.max_class_count,
                 _last_sortable_unique_id = EXCLUDED._last_sortable_unique_id,
                 _last_applied_at = EXCLUDED._last_applied_at
             WHERE {Students.PhysicalName}._last_sortable_unique_id < EXCLUDED._last_sortable_unique_id;
             //#endif
             """,
            new
            {
                created.StudentId,
                created.Name,
                created.MaxClassCount,
                SortableUniqueId = sortableUniqueId
            });

    // When the student and the classroom both have this or a later position, the enrollment was applied before. The
    // student may have dropped the class since then, so the row must not come back.
    private IReadOnlyList<MvSqlStatement> InsertEnrollment(
        StudentEnrolledInClassRoom enrolled,
        string sortableUniqueId) =>
    [
        new(
            $"""
             //#if (sqlserver)
             UPDATE {Enrollments.PhysicalName}
             SET _last_sortable_unique_id = @SortableUniqueId
             WHERE student_id = @StudentId
               AND class_room_id = @ClassRoomId
               AND _last_sortable_unique_id < @SortableUniqueId;

             //#endif
             INSERT INTO {Enrollments.PhysicalName}
                 (student_id, class_room_id, _last_sortable_unique_id)
             SELECT @StudentId, @ClassRoomId, @SortableUniqueId
             WHERE NOT EXISTS (
                 SELECT 1
                 FROM {Students.PhysicalName} s
                 CROSS JOIN {ClassRooms.PhysicalName} c
                 WHERE s.student_id = @StudentId
                   AND c.class_room_id = @ClassRoomId
                   AND s._last_sortable_unique_id >= @SortableUniqueId
                   AND c._last_sortable_unique_id >= @SortableUniqueId)
             //#if (sqlserver)
               AND NOT EXISTS (
                 SELECT 1 FROM {Enrollments.PhysicalName}
                 WHERE student_id = @StudentId AND class_room_id = @ClassRoomId);
             //#else
             ON CONFLICT (student_id, class_room_id) DO UPDATE SET
                 _last_sortable_unique_id = EXCLUDED._last_sortable_unique_id
             WHERE {Enrollments.PhysicalName}._last_sortable_unique_id < EXCLUDED._last_sortable_unique_id;
             //#endif
             """,
            new
            {
                enrolled.StudentId,
                enrolled.ClassRoomId,
                SortableUniqueId = sortableUniqueId
            }),
        RecountClassRoom(enrolled.ClassRoomId, sortableUniqueId),
        RecountStudent(enrolled.StudentId, sortableUniqueId)
    ];

    private IReadOnlyList<MvSqlStatement> DeleteEnrollment(
        StudentDroppedFromClassRoom dropped,
        string sortableUniqueId) =>
    [
        new(
            $"""
             DELETE FROM {Enrollments.PhysicalName}
             WHERE student_id = @StudentId
               AND class_room_id = @ClassRoomId
               AND _last_sortable_unique_id < @SortableUniqueId;
             """,
            new
            {
                dropped.StudentId,
                dropped.ClassRoomId,
                SortableUniqueId = sortableUniqueId
            }),
        RecountClassRoom(dropped.ClassRoomId, sortableUniqueId),
        RecountStudent(dropped.StudentId, sortableUniqueId)
    ];

    private MvSqlStatement RecountClassRoom(Guid classRoomId, string sortableUniqueId) =>
        new(
            $"""
             UPDATE {ClassRooms.PhysicalName}
             SET enrolled_count = (
                     SELECT COUNT(*) FROM {Enrollments.PhysicalName}
                     WHERE class_room_id = @ClassRoomId
                 ),
                 _last_sortable_unique_id = @SortableUniqueId,
                 //#if (sqlserver)
                 _last_applied_at = SYSUTCDATETIME()
                 //#else
                 _last_applied_at = NOW()
                 //#endif
             WHERE class_room_id = @ClassRoomId
               AND _last_sortable_unique_id < @SortableUniqueId;
             """,
            new
            {
                ClassRoomId = classRoomId,
                SortableUniqueId = sortableUniqueId
            });

    private MvSqlStatement RecountStudent(Guid studentId, string sortableUniqueId) =>
        new(
            $"""
             UPDATE {Students.PhysicalName}
             SET enrolled_count = (
                     SELECT COUNT(*) FROM {Enrollments.PhysicalName}
                     WHERE student_id = @StudentId
                 ),
                 _last_sortable_unique_id = @SortableUniqueId,
                 //#if (sqlserver)
                 _last_applied_at = SYSUTCDATETIME()
                 //#else
                 _last_applied_at = NOW()
                 //#endif
             WHERE student_id = @StudentId
               AND _last_sortable_unique_id < @SortableUniqueId;
             """,
            new
            {
                StudentId = studentId,
                SortableUniqueId = sortableUniqueId
            });
    //#if (postgres)

    // PostgreSQL identifier length limit is 63 bytes. Build a name that fits even when the
    // resolved physical table name is close to the limit.
    private static string BuildIndexName(string physicalTable, string suffix)
    {
        const int maxLength = 63;
        var prefix = "idx_";
        var tail = "_" + suffix;
        var available = maxLength - prefix.Length - tail.Length;

        if (physicalTable.Length <= available)
        {
            return prefix + physicalTable + tail;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(physicalTable))).Substring(0, 8).ToLowerInvariant();
        var headroom = available - 9;
        if (headroom < 1) headroom = 1;
        var head = physicalTable.Substring(0, Math.Min(headroom, physicalTable.Length));
        return prefix + head + "_" + hash + tail;
    }
    //#endif
}

public sealed class ClassRoomMvRow
{
    [MvColumn("class_room_id")]
    public Guid ClassRoomId { get; set; }

    [MvColumn("name")]
    public string Name { get; set; } = string.Empty;

    [MvColumn("max_students")]
    public int MaxStudents { get; set; }

    [MvColumn("enrolled_count")]
    public int EnrolledCount { get; set; }

    [MvColumn("_last_sortable_unique_id")]
    public string LastSortableUniqueId { get; set; } = string.Empty;

    [MvColumn("_last_applied_at")]
    public DateTimeOffset LastAppliedAt { get; set; }
}

public sealed class StudentMvRow
{
    [MvColumn("student_id")]
    public Guid StudentId { get; set; }

    [MvColumn("name")]
    public string Name { get; set; } = string.Empty;

    [MvColumn("max_class_count")]
    public int MaxClassCount { get; set; }

    [MvColumn("enrolled_count")]
    public int EnrolledCount { get; set; }

    [MvColumn("_last_sortable_unique_id")]
    public string LastSortableUniqueId { get; set; } = string.Empty;

    [MvColumn("_last_applied_at")]
    public DateTimeOffset LastAppliedAt { get; set; }
}

public sealed class EnrollmentMvRow
{
    [MvColumn("student_id")]
    public Guid StudentId { get; set; }

    [MvColumn("class_room_id")]
    public Guid ClassRoomId { get; set; }

    [MvColumn("enrolled_at")]
    public DateTimeOffset EnrolledAt { get; set; }

    [MvColumn("_last_sortable_unique_id")]
    public string LastSortableUniqueId { get; set; } = string.Empty;
}
