# DCB templates 11.2.0

The five Sekiban DCB starter templates now reference DCB 11.2.0 packages and Orleans 10.4.2.
Generated projects target net10.0 and run on Aspire 17.
These notes cover changes since templates 11.1.1.

## Library changes included

- **Missed Orleans stream events.** `MultiProjectionGrain` now checks the event store on eligible timer ticks even while the stream delivers events.
  Event-store reads can increase, especially on request-billed stores such as Cosmos DB and DynamoDB.
- **Status and rebuild.** Five new status fields track fallback checks, refreshes and applied or skipped events.
  These figures cannot prove that the projection is complete. To repair a gap beyond the safe window, `RebuildFromEventsAsync()` starts a full replay from the event store.

See the [DCB 11.2.0 library release notes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.0-library.en.md) for behaviour changes and known limits.

## Template changes

- **Development-only endpoints** in all five templates:
  `GET /api/projections/status?name=<projector>` returns the projection status, and
  `POST /api/projections/rebuild?name=<projector>` requests a full replay. A successful response means replay has started. It may still be running.
  Production applications need their own protected operation.
- **README.** Each template explains why a missed stream event can stay missing with the default settings and how to shorten the check interval.
  The default fallback check interval (60 seconds) is longer than the safe window (20 seconds, 5 seconds with SQLite).
  The safe position can advance past a missed event before the next check, leaving it out of the projection.
  To check more often, lower `FallbackCheckIntervalSeconds` to a positive value below the safe window in the API service’s `dynamicOptions` initializer.
  This increases reads and does not guarantee recovery.
- **YamlDotNet.** The AppHosts reference `YamlDotNet` 18.1.2 directly, because Aspire 17.0.2 brings 18.1.0,
  which is affected by [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h).

## Upgrading an existing project

Updating the template package leaves previously generated projects unchanged.

1. Set `SekibanDcbVersion` to `11.2.0` in `SekibanDcbTemplateVersion.props`. Update every silo before calling `RebuildFromEventsAsync`.
2. Add `<PackageReference Include="YamlDotNet" Version="18.1.2" />` to the AppHost project.
3. To adopt the endpoints, port the projection status and rebuild routes from a freshly generated project.

## Verification

Template CI covers packing, installation, generation, restore, build and tests.
The full local verification of all five templates passed on the template files of this release.

- All five templates were generated and run. Checks covered the API, CLI and Blazor pages.
- The status and rebuild endpoints were called in all five.
- Persistence across a restart was checked for the three non-AWS templates, and S3 offload for the two AWS templates.
  The AWS templates keep no data across a local restart by design.
