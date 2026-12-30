import { cookies } from "next/headers";

// This is NOT authentication. The cookie holds the ID of the user chosen on the page, and nothing proves
// that the visitor is that user. To add a login, take the ID from the session here instead of the cookie.
const COOKIE = "acting_user";

export async function getActingUserId(): Promise<string | null> {
  return (await cookies()).get(COOKIE)?.value ?? null;
}

export async function setActingUserId(userId: string | null): Promise<void> {
  const store = await cookies();
  if (userId === null) {
    store.delete(COOKIE);
    return;
  }
  store.set(COOKIE, userId, { httpOnly: true, sameSite: "lax", path: "/", maxAge: 60 * 60 * 24 * 365 });
}

/** The headers of a command: the API takes the organizer, the approver and the administrator from this user. */
export async function commandHeaders(): Promise<HeadersInit> {
  const userId = await getActingUserId();
  return {
    "Content-Type": "application/json",
    ...(userId ? { "X-Acting-User": userId } : {}),
  };
}
