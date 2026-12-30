"use client";

import Link from "next/link";
import { trpc } from "@/lib/trpc";
import { useActingUser } from "./use-acting-user";

export function ActingUserSelector() {
  const { user, users } = useActingUser();
  const utils = trpc.useUtils();
  const choose = trpc.actingUser.choose.useMutation({
    onSuccess: () => utils.actingUser.id.invalidate(),
  });

  return (
    <div className="space-y-2 text-sidebar-foreground">
      <label htmlFor="acting-user" className="text-xs text-sidebar-foreground/60">
        Acting as
      </label>
      <select
        id="acting-user"
        className="h-9 w-full rounded-lg border border-white/10 bg-sidebar px-2 text-sm"
        value={user?.userId ?? ""}
        disabled={!users || choose.isPending}
        onChange={(event) => choose.mutate({ userId: event.target.value || null })}
      >
        <option value="">{users ? "Choose a user" : "Loading users..."}</option>
        {users?.map((candidate) => (
          <option key={candidate.userId} value={candidate.userId}>
            {candidate.displayName}
            {candidate.isAdmin ? " (administrator)" : ""}
          </option>
        ))}
      </select>
      <p className="text-xs text-sidebar-foreground/60">
        This is not a login: everybody can act as every user.{" "}
        <Link href="/users" className="underline">
          Register a user
        </Link>
      </p>
    </div>
  );
}
