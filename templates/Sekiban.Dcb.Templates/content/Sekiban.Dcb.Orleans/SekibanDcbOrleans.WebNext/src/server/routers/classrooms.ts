import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { apiFailure } from "../lib/api-error-helpers";
import { listInputSchema, listUrl, type ListInput } from "../lib/query-source";

const classroomSchema = z.object({
  classRoomId: z.string().uuid(),
  name: z.string(),
  maxStudents: z.number(),
  enrolledCount: z.number(),
  remainingCapacity: z.number(),
  isFull: z.boolean(),
});

const createClassroomSchema = z.object({
  className: z.string().min(1, "Classroom name is required"),
  maxCapacity: z.number().min(1).max(100).default(20),
});

export async function fetchClassrooms(input: ListInput) {
  const res = await fetch(listUrl("classrooms", input));
  if (!res.ok) {
    throw await apiFailure(res, "Failed to fetch classrooms");
  }
  return z.array(classroomSchema).parse(await res.json());
}

export const classroomsRouter = router({
  list: publicProcedure
    .input(listInputSchema)
    .query(({ input }) => fetchClassrooms(input)),

  create: publicProcedure
    .input(createClassroomSchema)
    .mutation(async ({ input }) => {
      const classRoomId = crypto.randomUUID();
      const res = await fetch(`${process.env.API_BASE_URL}/api/classrooms`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          classRoomId,
          name: input.className,
          maxStudents: input.maxCapacity,
        }),
      });
      if (!res.ok) {
        throw await apiFailure(res, "Failed to create classroom");
      }
      return res.json();
    }),
});
