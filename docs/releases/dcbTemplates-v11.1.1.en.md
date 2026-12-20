# DCB templates 11.1.1

The five Sekiban DCB starter templates now reference DCB 11.1.1 packages and Orleans 10.4.2.
Generated projects target net10.0 and run on Aspire 17.
These notes cover changes since templates 11.1.0.

## Library changes included

- **Faster first queries after a cold start.** The first query can finish sooner once the projection catches up to the event store.
- **Checkpoint safety across clusters.** On stores that support compare-and-swap, a failed checkpoint read or a metadata mismatch triggers replay.
  The slot and payload are read separately, so an invalidation between reads can still go undetected.
  Coordinate version rewrites with other clusters that share the store.
- **DynamoDB.** When you set a custom service URL and an AWS region, the client uses that region to sign requests.
- **Projection status.** PostgreSQL in `LegacyAutoProvision` mode and file-backed SQLite databases remember successful schema creation per store instance.

See the [DCB 11.1.1 library release notes](dcb-v11.1.1-library.en.md) for consistency settings and known limits.

## Template changes

In **Decider and Decider.Aws**, WebNext routers now translate HTTP errors from the API into the corresponding tRPC codes.

- If the API returns 503 to any WebNext call (for example while a projection is still catching up), the browser receives `SERVICE_UNAVAILABLE` with the API message instead of a generic 500.
  The existing client retry can then recover once the API is ready. The routers do not retry.
- The messages for 403 admin checks, 409 conflicts and failed logins are unchanged.
  A locked account (423) maps to `FORBIDDEN`.
- WebNext keeps plain-text API error messages. Registration also handles validation errors in arrays and ProblemDetails responses.

Each template README links to the DCB 11.1.1 library release notes.

## Upgrading an existing project

Updating the template package leaves previously generated projects unchanged.

1. Set `SekibanDcbVersion` to `11.1.1` in `SekibanDcbTemplateVersion.props`.
2. To adopt HTTP status handling in WebNext, port the changes from a freshly generated Decider or Decider.Aws project to
   `src/server/lib/api-error-helpers.ts` and `src/server/routers/`.

## Verification

Template CI covers packing, installation, generation, restore, build and tests.
The full local verification passed.

- All five templates were generated and run. Checks covered the API, CLI, persistence, S3 and Blazor pages.
- A stub API supplied the WebNext status and message test cases. The client recovered from a temporary 503 on retry.
- The first dashboard load after a cold start also passed.
