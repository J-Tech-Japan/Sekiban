import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { apiFailure } from "../lib/api-error-helpers";
import { listInputSchema } from "../lib/query-source";
import { fetchClassrooms } from "./classrooms";
import { fetchStudents } from "./students";

const enrollStudentSchema = z.object({
  studentId: z.string().uuid(),
  classRoomId: z.string().uuid(),
});

const dropStudentSchema = z.object({
  studentId: z.string().uuid(),
  classRoomId: z.string().uuid(),
});

export const enrollmentsRouter = router({
  /** The students, the classrooms, and the enrollments that follow from them, all from the same source. */
  overview: publicProcedure
    .input(listInputSchema.pick({ source: true, waitForSortableUniqueId: true }))
    .query(async ({ input }) => {
      const [students, classrooms] = await Promise.all([fetchStudents(input), fetchClassrooms(input)]);
      const classroomNames = new Map(classrooms.map((classroom) => [classroom.classRoomId, classroom.name]));
      const enrollments = students.flatMap((student) =>
        student.enrolledClassRoomIds.flatMap((classRoomId) => {
          const classRoomName = classroomNames.get(classRoomId);
          return classRoomName === undefined
            ? []
            : [
                {
                  studentId: student.studentId,
                  studentName: student.name,
                  maxClassCount: student.maxClassCount,
                  classRoomId,
                  classRoomName,
                },
              ];
        })
      );
      return { students, classrooms, enrollments };
    }),

  enroll: publicProcedure
    .input(enrollStudentSchema)
    .mutation(async ({ input }) => {
      const res = await fetch(`${process.env.API_BASE_URL}/api/enrollments/add`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          studentId: input.studentId,
          classRoomId: input.classRoomId,
        }),
      });
      if (!res.ok) {
        throw await apiFailure(res, "Failed to enroll student");
      }
      return res.json();
    }),

  drop: publicProcedure.input(dropStudentSchema).mutation(async ({ input }) => {
    const res = await fetch(
      `${process.env.API_BASE_URL}/api/enrollments/drop`,
      {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          studentId: input.studentId,
          classRoomId: input.classRoomId,
        }),
      }
    );
    if (!res.ok) {
      throw await apiFailure(res, "Failed to drop student");
    }
    return res.json();
  }),
});
