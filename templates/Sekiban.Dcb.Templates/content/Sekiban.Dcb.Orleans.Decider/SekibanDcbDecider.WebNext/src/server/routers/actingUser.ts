import { z } from "zod";
import { router, publicProcedure } from "../api/trpc";
import { getActingUserId, setActingUserId } from "../lib/acting-user";

export const actingUserRouter = router({
  id: publicProcedure.query(getActingUserId),

  choose: publicProcedure
    .input(z.object({ userId: z.string().uuid().nullable() }))
    .mutation(({ input }) => setActingUserId(input.userId)),
});
