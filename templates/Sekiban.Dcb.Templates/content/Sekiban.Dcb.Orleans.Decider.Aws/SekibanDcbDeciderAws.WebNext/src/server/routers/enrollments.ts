import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { apiFailure } from "../lib/api-error-helpers";

const enrollmentSchema = z.object({
  studentId: z.string().uuid(),
  studentName: z.string(),
  classRoomId: z.string().uuid(),
  classRoomName: z.string(),
});

const enrollStudentSchema = z.object({
  studentId: z.string().uuid(),
  classRoomId: z.string().uuid(),
});

const dropStudentSchema = z.object({
  studentId: z.string().uuid(),
  classRoomId: z.string().uuid(),
});

export const enrollmentsRouter = router({
  list: publicProcedure
    .input(
      z.object({
        pageNumber: z.number().default(1),
        pageSize: z.number().default(100),
        waitForSortableUniqueId: z.string().optional(),
      })
    )
    .query(async ({ input }) => {
      const params = new URLSearchParams();
      params.set("pageNumber", input.pageNumber.toString());
      params.set("pageSize", input.pageSize.toString());
      if (input.waitForSortableUniqueId) {
        params.set("waitForSortableUniqueId", input.waitForSortableUniqueId);
      }

      const res = await fetch(`${process.env.API_BASE_URL}/api/enrollments?${params.toString()}`);
      if (!res.ok) {
        throw await apiFailure(res, "Failed to fetch enrollments");
      }
      return z.array(enrollmentSchema).parse(await res.json());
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
