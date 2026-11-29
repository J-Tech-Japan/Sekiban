# DCB templates 11.0.1

The five starter templates for Sekiban DCB 11.0.1. Generated projects reference the 11.0.1 packages and Orleans 10.4.2, and target net10.0. These notes cover the changes since templates 10.25.1.

## Library changes included

- 11.0.1: `ResultBox` belongs to the WithResult surface only. The WithResult template (`Sekiban.Dcb.Orleans`) keeps using `ResultBox` and references `ResultBoxes` 0.4.1. The WithoutResult and Decider templates (`Sekiban.Dcb.Orleans.WithoutResult`, `.WithoutResult.Aws`, `.Decider`, `.Decider.Aws`) no longer use `ResultBox` and no longer reference `ResultBoxes`. See the 11.0.1 library release notes and the migration guide, `docs/dcb_llm/24_migrating_to_11.md`.

## Template changes

These fixes come from running the generated apps of all five templates feature by feature. Most domain and API fixes were also applied to the matching `internalUsages` samples.

- **Students and classrooms (all templates).** Enrolling into a classroom that was never created, or enrolling a student that was never created, is rejected ("ClassRoom does not exist", "Student does not exist") instead of writing an event or failing with a cast error. `GET /api/students/{id}` and `/api/classrooms/{id}` return 404 for an unknown id, and a classroom returns its concrete payload. Creating a classroom validates Name (1 to 100 characters) and MaxStudents (1 to 100).
- **Errors.** In all templates, `pageNumber`/`pageSize` below 1 and an unparsable `waitForSortableUniqueId` return 400, and when a command fails, the Blazor and WebNext clients show the server's error message (a 409 conflict shows a reload-and-retry message). In the WithoutResult and Decider templates, validation failures return 400 ProblemDetails with `errors` by property instead of 500.
- **Projection admin routes (Development).** An unknown projector name returns 404 instead of activating a grain that logs failures.
- **Local data.** The Orleans, WithoutResult and Decider AppHosts keep Postgres and Azurite data in named volumes, so data survives an AppHost restart. Each generated app gets its own UserSecretsId. The AWS templates stay ephemeral on purpose. In the AWS templates, the ApiService creates the S3 snapshot bucket in Development when it points at a local emulator, so snapshot offload works locally.
- **CLI (Orleans, WithoutResult, Decider).** `-P` is always `--profile`; the projector option is `-p, --projector`. Errors are written to stderr and exit 1. The event cache is kept per connection: the folder name is a keyed hash (HMAC) of the full connection, so no secret appears in it and a password change gives a new cache. The connection is shown redacted. `save` includes the projector version in file names. `delete` and `cache-clear` accept `--yes`. `-d sqlite --sqlite-path <file>` reads the SQLite event store. Each generated CLI gets its own UserSecretsId.
- **Decider and Decider.Aws.** Decider.Aws now has the same meeting-room domain as Decider. Room create and update are admin-only. Cancel and hold are allowed for the organizer or an administrator, with the acting user taken from the token; others get 403. Reject and approval decisions apply only to a held reservation awaiting that approval, and are recorded atomically with the confirmation or rejection. Cancelling withdraws a pending approval request. Projector versions were raised where their state changed, so those projections are rebuilt. Refresh tokens get a 60-second grace after rotation. WebNext uses zod 4.6.7.

## Existing projects

Updating the template package does not change a project you already generated. A project generated from the 10.x templates moves to 11.0.1 like any other application: follow the migration guide. For the Orleans (WithResult) template, also raise `ResultBoxes` to 0.4.1 in the Domain project; otherwise NuGet reports a package downgrade (NU1605). The template fixes above are not applied automatically; compare with a newly generated project to take the ones you want.
