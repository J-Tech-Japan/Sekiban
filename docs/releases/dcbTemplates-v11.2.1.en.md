# DCB templates 11.2.1

The five Sekiban DCB starter templates now reference DCB 11.2.1 packages. Orleans stays at 10.4.2.
Generated projects target net10.0 and run on Aspire 17.
These notes cover changes since templates 11.2.0.

## Library changes included

DCB 11.2.1 mainly fixes bugs. These fixes matter most to a project generated from the templates:

- **Tag state after an idempotent append.** A cached tag state no longer stays at its old version after a unique-key append.
- **Idle materialized views on Orleans.** A view that receives no calls keeps applying events. Orleans could collect it before.
- **DynamoDB and SQLite.** Projection-state timestamps are returned as UTC instead of local time.

See the [DCB 11.2.1 library release notes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.en.md) for all changes and the upgrade checklist.

## Template changes

### Decider templates (`sekiban-dcb-decider`, `sekiban-dcb-decider-aws`)

- **Command validation.** The enrollment and meeting-room command handlers now load the current state, narrow it with a type switch,
  call the event decider's `Validate` with the narrowed state, and then create the event.
  They reject an unexpected state with `CommandRejectedException`, which the API answers with HTTP 400. The README describes the pattern.
- **Reservations.** A draft or a quick reservation for an inactive room is rejected.
  Both now check and store the selected equipment in the same way.
- **Location name.** Changing a forecast's location to its current name succeeds without writing an event. The handler no longer inspects an exception message to decide this.
- **Monthly limit.** `ActiveRequestCount` is now `RequestsCountedTowardLimit`. The rule is unchanged: cancelled reservations still count.
- **Removed.** The four `/api/weatherforecast/generic` routes and their two queries, the commands `StartApprovalFlow`, `ExpireReservation` and `UpdateReservationDetails`,
  and `CreateAndHoldReservationWorkflow`. The template screens did not use them.

### Other templates

- **409 for conflicts** in `sekiban-dcb-orleans-withoutresult` and `sekiban-dcb-orleans-aws`.
  A command that loses a race on a tag is answered with HTTP 409, as in the Decider templates.
- **Temperature** in `sekiban-dcb-orleans`. `temperatureC` in the create request is now a plain integer.
  A value outside -50 to 50 is rejected with HTTP 400. It used to be moved to the nearest limit.

### All five templates

- **Removed.** The unused `UpdateWeatherForecast` command and its `WeatherForecastUpdated` event.
  The unused tags `StudentCodeTag` and `YearlyStudentsTag` are removed from the four templates that had them.

## Upgrading an existing project

Updating the template package leaves previously generated projects unchanged.

1. Set `SekibanDcbVersion` to `11.2.1` in `SekibanDcbTemplateVersion.props` and follow the upgrade checklist in the library release notes.
2. The template changes are optional. Port the ones you want from a freshly generated project.
3. **Keep every event type that your event store already contains.** If your application wrote `WeatherForecastUpdated`, `ReservationDetailsUpdated` or `ReservationExpiredCommitted`,
   do not remove the type, its registration or its projection code.

## Verification

Template CI covers packing, installation, generation, restore, build and tests.
The full local verification of all five templates passed on the template files of this release, with the public DCB 11.2.1 packages.

- All five templates were generated and run. Checks covered the API, the CLI, the Blazor pages and the projection status and rebuild endpoints.
- The three non-AWS templates were also run with Orleans streams on Azure Queues and with the SQLite event store.
- In `sekiban-dcb-decider`, the Next.js pages in the menu were opened, and a reservation was created and cancelled in the browser.
- Persistence across a restart was checked for the three non-AWS templates, and S3 offload for the two AWS templates.
  The AWS templates keep no data across a local restart by design.
