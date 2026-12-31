import { z } from "zod";

/** The same lists are kept twice: in tables by a materialized view, and in memory by a projection. */
export const querySourceSchema = z.enum(["materialized-view", "memory"]).default("materialized-view");

export const listInputSchema = z.object({
  source: querySourceSchema,
  pageNumber: z.number().optional(),
  pageSize: z.number().optional(),
  waitForSortableUniqueId: z.string().optional(),
});

export type ListInput = z.infer<typeof listInputSchema>;

// The API waits up to 10 seconds for a change and then answers 504. No answer at all must also become an error.
const LIST_TIMEOUT_MS = 15_000;

/** Reads a list from the chosen source. */
export function fetchList(name: "students" | "classrooms", input: ListInput): Promise<Response> {
  return fetch(listUrl(name, input), { signal: AbortSignal.timeout(LIST_TIMEOUT_MS) });
}

/** The address of a list in the chosen source. Without a page size the API returns its default number of rows. */
function listUrl(name: "students" | "classrooms", input: ListInput): string {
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
