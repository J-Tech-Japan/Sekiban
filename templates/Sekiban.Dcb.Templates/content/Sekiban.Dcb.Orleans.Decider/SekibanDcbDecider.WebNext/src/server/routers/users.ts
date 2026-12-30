import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { commandHeaders } from "../lib/acting-user";
import { apiFailure } from "../lib/api-error-helpers";

const userDirectoryItemSchema = z.object({
  userId: z.string().uuid(),
  displayName: z.string(),
  email: z.string(),
  department: z.string().nullable().optional(),
  isActive: z.boolean(),
  registeredAt: z.string(),
  monthlyReservationLimit: z.number(),
  isAdmin: z.boolean(),
});

export const usersRouter = router({
  list: publicProcedure
    .input(
      z.object({
        pageNumber: z.number().default(1),
        pageSize: z.number().default(100),
        activeOnly: z.boolean().optional(),
        waitForSortableUniqueId: z.string().optional(),
      })
    )
    .query(async ({ input }) => {
      const params = new URLSearchParams();
      params.set("pageNumber", input.pageNumber.toString());
      params.set("pageSize", input.pageSize.toString());
      if (input.activeOnly !== undefined) {
        params.set("activeOnly", input.activeOnly ? "true" : "false");
      }
      if (input.waitForSortableUniqueId) {
        params.set("waitForSortableUniqueId", input.waitForSortableUniqueId);
      }

      const res = await fetch(`${process.env.API_BASE_URL}/api/users?${params.toString()}`);
      if (!res.ok) {
        throw await apiFailure(res, "Failed to fetch users");
      }
      const data = await res.json();
      return z.array(userDirectoryItemSchema).parse(data);
    }),

  // Needs no acting user: the first user, and the first administrator, must come from somewhere
  register: publicProcedure
    .input(
      z.object({
        displayName: z.string().min(1),
        email: z.string().email(),
        department: z.string().optional(),
        isAdmin: z.boolean(),
      })
    )
    .mutation(async ({ input }) => {
      const res = await fetch(`${process.env.API_BASE_URL}/api/users`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(input),
      });
      if (!res.ok) {
        throw await apiFailure(res, "Failed to register the user");
      }
      return z.object({ userId: z.string().uuid(), sortableUniqueId: z.string() }).parse(await res.json());
    }),

  updateMonthlyLimit: publicProcedure
    .input(
      z.object({
        userId: z.string().uuid(),
        monthlyReservationLimit: z.number().int().min(1),
      })
    )
    .mutation(async ({ input }) => {
      const headers = await commandHeaders();
      const res = await fetch(`${process.env.API_BASE_URL}/api/users/${input.userId}/monthly-limit`, {
        method: "POST",
        headers,
        body: JSON.stringify({
          monthlyReservationLimit: input.monthlyReservationLimit,
        }),
      });
      if (!res.ok) {
        throw await apiFailure(res, "Failed to update monthly limit");
      }
      return res.json();
    }),
});
