"use client";

import { trpc } from "@/lib/trpc";

/**
 * The user in whose name the pages send commands, and the users to choose from.
 * This is a choice, not a login: hiding a button for others only keeps the pages clear.
 */
export function useActingUser() {
  const { data: userId } = trpc.actingUser.id.useQuery();
  const { data: users, isError } = trpc.users.list.useQuery(
    { pageNumber: 1, pageSize: 1000, activeOnly: true },
    // The API answers only after its views are ready, so keep trying while it starts
    { retry: true, retryDelay: (attempt) => Math.min(1000 * 2 ** attempt, 15000) }
  );
  const user = users?.find((candidate) => candidate.userId === userId) ?? null;
  return { user, users, isError, isAdmin: user?.isAdmin ?? false };
}
