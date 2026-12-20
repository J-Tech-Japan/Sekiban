import { apiStatusError, extractErrorMessage } from "../lib/api-error-helpers";
import { TRPCError } from "@trpc/server";
import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import {
  clearSessionCookies,
  getSessionTokens,
  refreshSessionTokens,
  setSessionCookies,
} from "../lib/auth-helpers";

// Schema for user info response
const userInfoSchema = z.object({
  id: z.string(),
  email: z.string(),
  displayName: z.string().nullable(),
  roles: z.array(z.string()),
  isAuthenticated: z.boolean(),
});

// Schema for token response
const tokenResponseSchema = z.object({
  accessToken: z.string(),
  refreshToken: z.string(),
  accessTokenExpires: z.string(),
  refreshTokenExpires: z.string(),
});

export const authRouter = router({
  // Register via BFF - creates Identity + EventSource and signs in
  register: publicProcedure
    .input(
      z.object({
        email: z.string().email(),
        password: z.string().min(8),
        displayName: z.string().min(1).max(200).optional(),
      })
    )
    .mutation(async ({ input }) => {
      const registerRes = await fetch(`${process.env.API_BASE_URL}/auth/register`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          email: input.email,
          password: input.password,
          displayName: input.displayName ?? null,
        }),
      });

      if (!registerRes.ok) {
        const message = await extractErrorMessage(registerRes, "Registration failed", "registration");
        throw apiStatusError(registerRes.status, message);
      }

      const loginRes = await fetch(`${process.env.API_BASE_URL}/auth/login`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          email: input.email,
          password: input.password,
          useCookies: false,
        }),
      });

      if (!loginRes.ok) {
        throw apiStatusError(loginRes.status, "Registration succeeded but auto login failed");
      }

      const tokenData = tokenResponseSchema.parse(await loginRes.json());

      await setSessionCookies({
        accessToken: tokenData.accessToken,
        refreshToken: tokenData.refreshToken,
        refreshExpiresAt: new Date(tokenData.refreshTokenExpires),
      });

      const userRes = await fetch(`${process.env.API_BASE_URL}/auth/me`, {
        headers: { Authorization: `Bearer ${tokenData.accessToken}` },
      });

      if (userRes.ok) {
        return userInfoSchema.parse(await userRes.json());
      }

      return {
        id: "",
        email: input.email,
        displayName: input.displayName ?? null,
        roles: [] as string[],
        isAuthenticated: true,
      };
    }),
  // Login via BFF - stores JWT server-side
  login: publicProcedure
    .input(
      z.object({
        email: z.string().email(),
        password: z.string().min(1),
      })
    )
    .mutation(async ({ input }) => {
      // Call API server for JWT login
      const res = await fetch(`${process.env.API_BASE_URL}/auth/login`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          email: input.email,
          password: input.password,
          useCookies: false, // Request JWT tokens
        }),
      });

      if (!res.ok) {
        if (res.status === 401) {
          throw apiStatusError(401, "Invalid email or password");
        }
        if (res.status === 423) {
          throw apiStatusError(423, "Account is locked. Please try again later.");
        }
        throw apiStatusError(res.status, "Login failed");
      }

      const tokenData = tokenResponseSchema.parse(await res.json());

      await setSessionCookies({
        accessToken: tokenData.accessToken,
        refreshToken: tokenData.refreshToken,
        refreshExpiresAt: new Date(tokenData.refreshTokenExpires),
      });

      // Return user info (extracted from token or fetched)
      const userRes = await fetch(`${process.env.API_BASE_URL}/auth/me`, {
        headers: { Authorization: `Bearer ${tokenData.accessToken}` },
      });

      if (userRes.ok) {
        return userInfoSchema.parse(await userRes.json());
      }

      // Fallback minimal user info
      return {
        id: "",
        email: input.email,
        displayName: null,
        roles: [] as string[],
        isAuthenticated: true,
      };
    }),

  // Logout - clear server-side tokens
  logout: publicProcedure.mutation(async () => {
    await clearSessionCookies();

    return { success: true };
  }),

  // Get current auth status
  status: publicProcedure.query(async () => {
    const session = await getSessionTokens();
    if (!session) {
      return {
        id: "",
        email: "",
        displayName: null,
        roles: [] as string[],
        isAuthenticated: false,
      };
    }

    // Fetch current user info using stored token
    try {
      const res = await fetch(`${process.env.API_BASE_URL}/auth/me`, {
        headers: { Authorization: `Bearer ${session.accessToken}` },
      });

      if (res.ok) {
        return userInfoSchema.parse(await res.json());
      }

      if (res.status !== 401) {
        // The API is unavailable or failed; the session may still be fine, so keep the cookies.
        throw new TRPCError({ code: "SERVICE_UNAVAILABLE", message: "Authentication service unavailable" });
      }

      // The access token expired: refresh (shared with the SSE proxies; see refreshSessionTokens)
      const refreshed = await refreshSessionTokens();
      if (refreshed.status === "unavailable") {
        throw new TRPCError({ code: "SERVICE_UNAVAILABLE", message: "Authentication service unavailable" });
      }

      if (refreshed.status === "ok") {
        const retryRes = await fetch(`${process.env.API_BASE_URL}/auth/me`, {
          headers: { Authorization: `Bearer ${refreshed.accessToken}` },
        });

        if (retryRes.ok) {
          return userInfoSchema.parse(await retryRes.json());
        }
        if (retryRes.status !== 401) {
          throw new TRPCError({ code: "SERVICE_UNAVAILABLE", message: "Authentication service unavailable" });
        }
      }

      // No usable session (the refresh token was rejected, or the new token is not accepted).
      // The cookies are not cleared here; a later login overwrites them and logout clears them.
      return {
        id: "",
        email: "",
        displayName: null,
        roles: [] as string[],
        isAuthenticated: false,
      };
    } catch (error) {
      if (error instanceof TRPCError) {
        throw error;
      }
      // Network error reaching the API: report it as retryable and keep the cookies.
      throw new TRPCError({ code: "SERVICE_UNAVAILABLE", message: "Authentication service unavailable" });
    }
  }),
});
