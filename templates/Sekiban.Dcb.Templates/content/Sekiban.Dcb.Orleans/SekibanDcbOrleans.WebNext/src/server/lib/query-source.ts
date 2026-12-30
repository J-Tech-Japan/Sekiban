import { z } from "zod";

/** The same lists are kept twice: in memory by a projection, and in tables by a materialized view. */
export const querySourceSchema = z.enum(["memory", "materialized-view"]).default("memory");

export const listInputSchema = z.object({
  source: querySourceSchema,
  pageNumber: z.number().optional(),
  pageSize: z.number().optional(),
  waitForSortableUniqueId: z.string().optional(),
});

export type ListInput = z.infer<typeof listInputSchema>;

/** The address of a list in the chosen source. Without a page size the API returns its default number of rows. */
export function listUrl(name: "students" | "classrooms", input: ListInput): string {
  const params = new URLSearchParams();
  if (input.pageNumber) {
    params.set("pageNumber", input.pageNumber.toString());
  }
  if (input.pageSize) {
    params.set("pageSize", input.pageSize.toString());
  }
  if (input.waitForSortableUniqueId) {
    params.set("waitForSortableUniqueId", input.waitForSortableUniqueId);
  }
  const path = input.source === "materialized-view" ? `/api/mv/${name}` : `/api/${name}`;
  return `${process.env.API_BASE_URL}${path}?${params.toString()}`;
}
