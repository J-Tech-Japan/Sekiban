using Dcb.ImmutableModels.Events.ClassRoom;
using Dcb.ImmutableModels.Events.Enrollment;
using Dcb.ImmutableModels.Events.Student;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;

namespace Dcb.EventSource.MaterializedViews;

/// <summary>
///     Materialized view for classrooms, students and enrollments.
///     The lists of the API read these tables.
///     Names are ordered by character code.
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
             CREATE TABLE IF NOT EXISTS {ClassRooms.PhysicalName} (
                 class_room_id UUID PRIMARY KEY,
                 name TEXT COLLATE "C" NOT NULL,
                 max_students INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {Students.PhysicalName} (
                 student_id UUID PRIMARY KEY,
                 name TEXT COLLATE "C" NOT NULL,
                 max_class_count INT NOT NULL,
                 enrolled_count INT NOT NULL DEFAULT 0,
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS {Enrollments.PhysicalName} (
                 student_id UUID NOT NULL,
                 class_room_id UUID NOT NULL,
                 enrolled_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                 _last_sortable_unique_id TEXT COLLATE "C" NOT NULL,
                 PRIMARY KEY (student_id, class_room_id)
             );
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await ctx.ExecuteAsync(
            $"""
             CREATE INDEX IF NOT EXISTS {MvNames.Index(Enrollments.PhysicalName, "class_room")}
             ON {Enrollments.PhysicalName} (class_room_id);
             """,
            cancellationToken: cancellationToken).ConfigureAwait(false);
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
             ON CONFLICT (student_id, class_room_id) DO UPDATE SET
                 _last_sortable_unique_id = EXCLUDED._last_sortable_unique_id
             WHERE {Enrollments.PhysicalName}._last_sortable_unique_id < EXCLUDED._last_sortable_unique_id;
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
                 _last_applied_at = NOW()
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
                 _last_applied_at = NOW()
             WHERE student_id = @StudentId
               AND _last_sortable_unique_id < @SortableUniqueId;
             """,
            new
            {
                StudentId = studentId,
                SortableUniqueId = sortableUniqueId
            });
}
