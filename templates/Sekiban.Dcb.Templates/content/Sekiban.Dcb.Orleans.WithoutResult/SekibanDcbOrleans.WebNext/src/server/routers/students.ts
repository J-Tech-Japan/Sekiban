import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { apiFailure } from "../lib/api-error-helpers";
import { listInputSchema, listUrl, type ListInput } from "../lib/query-source";

const studentSchema = z.object({
  studentId: z.string().uuid(),
  name: z.string(),
  maxClassCount: z.number(),
  enrolledClassRoomIds: z.array(z.string().uuid()),
});

const createStudentSchema = z.object({
  name: z.string().min(1, "Student name is required"),
  maxClassCount: z.number().min(1).max(10).default(5),
});

export async function fetchStudents(input: ListInput) {
  const res = await fetch(listUrl("students", input));
  if (!res.ok) {
    throw await apiFailure(res, "Failed to fetch students");
  }
  return z.array(studentSchema).parse(await res.json());
}

export const studentsRouter = router({
  list: publicProcedure
    .input(listInputSchema)
    .query(({ input }) => fetchStudents(input)),

  create: publicProcedure
    .input(createStudentSchema)
    .mutation(async ({ input }) => {
      const studentId = crypto.randomUUID();
      const res = await fetch(`${process.env.API_BASE_URL}/api/students`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          studentId,
          name: input.name,
          maxClassCount: input.maxClassCount,
        }),
      });
      if (!res.ok) {
        throw await apiFailure(res, "Failed to create student");
      }
      return res.json();
    }),
});
