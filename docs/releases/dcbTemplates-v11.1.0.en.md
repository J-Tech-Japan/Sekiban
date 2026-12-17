# DCB templates 11.1.0

These are the five starter templates for Sekiban DCB 11.1.0. Generated projects reference the 11.1.0 packages and Orleans 10.4.2, target net10.0, and run on Aspire 17. These notes cover the changes since templates 11.0.1.

## Library changes included

- **11.1.0** adds the following. See the 11.1.0 library release notes.
  - External values: deletable personal data referenced by events.
  - Physical `Erase` for unsafe-window materialized views.
  - Retirement of old classic materialized view versions.
  - Several fixes.
- **No samples in the templates.** The templates do not turn these opt-in features on, because each one needs setup in the application. Every template README links to the docs instead:
  - `docs/dcb_llm/25_external_values.md`
  - `20_materialized_view.md`
  - `21_unsafe_window_materialized_view.md`

## Template changes

- **Aspire 17.** All Aspire packages move to `17.0.2`, and `CommunityToolkit.Aspire.Hosting.PostgreSQL.Extensions` to `17.0.0`.
  - **AppHost form.** The AppHosts use the form Aspire 17 recommends: `Microsoft.NET.Sdk` with explicit `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` references, and `AddDotnetProject(name, path)` instead of `AddProject<T>`.
  - **Nothing else changes.** Resource names, ports, references and startup order are the same. The Decider AppHost keeps its `http` launch profile.
  - **No warnings.** Generated apps build without Aspire or obsolete-API warnings.
- **Other packages.**
  - `Microsoft.Extensions.ServiceDiscovery` and `Microsoft.Extensions.Http.Resilience` move to `11.1.0`.
  - The ASP.NET Core packages (OpenApi, JwtBearer, Identity.EntityFrameworkCore) move to `10.0.16`.
  - `OpenTelemetry.Extensions.Hosting` and the OTLP exporter move to `1.22.0`. The AspNetCore, Http and Runtime instrumentation packages move to `1.21.0`, their latest stable release.
- **Decider and Decider.Aws WebNext.**
  - **Signed-out dashboard.** It no longer calls the rooms and reservations lists, which failed with 500.
  - **Unauthorized calls.** A call without a valid session now returns tRPC `UNAUTHORIZED` instead of 500.
- **Verification runbook** (`templates/Sekiban.Dcb.Templates/verification`, not packed). It now gets DCP and the dashboard from the Aspire CLI (`aspire setup`).

## Known issues

- **Fresh app, first dashboard load.** On a freshly generated Decider app, the first dashboard load after sign-in can fail once for the rooms and reservations lists while many projections start at the same time. Reloading works. This is library behaviour, not a template change, and it is being investigated separately.
- **AWS templates on LocalStack.** The DynamoDB client uses the region from your local AWS configuration, not the AppHost's `AWS__Region`. The app works, but look for the tables in that region when you inspect LocalStack.

## Existing projects

Updating the template package does not change a project you already generated.

To move a project to 11.1.0:
1. Raise the `Sekiban.Dcb.*` references to 11.1.0.
2. To adopt Aspire 17, update the Aspire packages, and move the AppHost to `Microsoft.NET.Sdk` with `Aspire.Hosting.AppHost`, `Aspire.Hosting.Dotnet` and `AddDotnetProject`, as a newly generated project does.
