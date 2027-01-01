# DCB templates 11.3.0

The five Sekiban DCB starter templates now generate **.NET 11** projects that reference DCB 11.3.0 packages. Orleans stays at 10.4.2 and Aspire at 17.
These notes cover changes since templates 11.2.1. Several defaults are different, so a new project looks different from one generated earlier.
Projects that you already generated do not change.

## What is different in a new project

| | Templates 11.2.1 | Templates 11.3.0 |
|---|---|---|
| Target framework | net10.0 | net11.0 with C# 15; the .NET 11 SDK is required |
| Pages of `sekiban-dcb-orleans`, `-orleans-withoutresult`, `-orleans-aws` | Blazor | **React** (Next.js); `--Frontend blazor` gives Blazor |
| Pages of the two Decider templates | Blazor and React together | One of them: React, or `--Frontend blazor` |
| Events and grains, Azure templates | PostgreSQL and Azure Storage | **Cosmos DB** |
| Streams, Azure templates | Azure Queue Storage | **Event Hubs** |
| Materialized views, Azure templates | PostgreSQL | **SQL Server**; `--ViewDatabase postgres` gives PostgreSQL |
| Login of the two Decider templates | Sample login | **No login** |
| Deployment to Azure | Handwritten Bicep files | `aspire deploy` |

The Azure templates are `sekiban-dcb-orleans`, `sekiban-dcb-orleans-withoutresult` and `sekiban-dcb-decider`.
The AWS templates are `sekiban-dcb-orleans-aws` and `sekiban-dcb-decider-aws`. They keep events in DynamoDB and views in PostgreSQL.

## Library changes included

- **Materialized views follow the stream.** An idle view reads the event store every 60 seconds instead of about every 5 seconds.
  This lowers the cost of a store that charges for each read.
- **Failed reads.** A multi-projection grain does not finish its catch-up when the event store cannot be read.

See the [DCB 11.3.0 library release notes](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.en.md) for all changes.

## Template changes

### All five templates

- **Choice of the pages.** `--Frontend react` (default) or `--Frontend blazor`. Both have the same features, and the generated project contains only the chosen one.
  The browser calls only the server of the pages, which calls the API. So the APIs have no CORS settings any more. React needs Node.js 20 or later.
- **Closed states.** The state types are `closed`. A `switch` that forgets a state does not build.
- **Lists from materialized views.** The pages for students, classrooms and enrollments read from a materialized view first.
  While a view is built for the first time, its lists answer HTTP 503 with `Retry-After`.
- **Deployment from GitHub Actions.** `.github/workflows/deploy.yml` starts by hand and stores no key of the cloud in GitHub. The README has the setup.

### Azure templates

- **`aspire deploy`.** The AppHost that starts the application locally also describes the Azure resources. Choose the shape with `AzureDeployment:Shape`:
  everything on Container Apps (`aca`, default), or the API on App Service and the pages on Container Apps (`appservice-api`, plan B1, B2 or P0v3).
- **Choice of the services.** The section `Stack` in `appsettings.json` of the AppHost selects Cosmos DB or PostgreSQL for events, Cosmos DB or Azure Storage for grains,
  and Event Hubs or Azure Queue Storage for streams.

### Decider templates

- **State machines.** Reservations, approval requests and users are explicit state machines. Lean models prove statements about them and generate the table that the C# tests run.
  You need Lean only to change a model.
- **Change the time of a reservation.** There is a command, an API route and a dialog. A hold cannot be confirmed after its start, and a confirmed reservation cannot be cancelled after its end.
- **No login.** The selector "Acting as" chooses who acts. **It protects nothing**: add your own login, or restrict who can reach the application, before you use it in production.
- **Users.** `DeactivateUser` and `ReactivateUser` are new commands without an API route or page. A deactivated user cannot make reservations, also not as an administrator.
- **All lists** of rooms, reservations, approvals and users come from materialized views.
- **Calendar.** The button `+N` for more reservations can be clicked again.
- **Removed.** The login with its access events and commands, the events for external identities, and the types for equipment lending. Rooms keep their equipment names.

### AWS templates

- **The CDK deployment.** The generated project now contains the start file of the CDK application, which the package left out before.
  Every run of `deploy.sh` starts the new images. Before, a second deployment kept the old ones.
- **Encrypted RDS storage.** See "Existing projects" before you apply this to a stack that is already deployed.
- **Views.** `sekiban-dcb-orleans-aws` always runs its materialized views, in the PostgreSQL database that it has for Orleans.
- **Who can reach the application.** The stack of `sekiban-dcb-decider-aws` lets in only the addresses in `access.allowedCidrs`. The stack of `sekiban-dcb-orleans-aws` has no such restriction.

The [deployment guide](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/16_deployment.md) has the steps for Azure and AWS, approximate costs, and what to expect in operation.

## Existing projects

Updating the template package leaves previously generated projects unchanged.

1. To use the new library, set `SekibanDcbVersion` to `11.3.0` in `SekibanDcbTemplateVersion.props` and read the library release notes. This needs no other template change: the libraries support net10.0 and net11.0.
2. The template changes are optional. Port the ones you want from a freshly generated project.
3. **Keep every event type that your event store already contains.** The Decider templates removed `UserAccessGranted`, `UserAccessDeactivated`, `UserAccessReactivated`, `UserRoleGranted`, `UserRoleRevoked`,
   `ExternalIdentityLinked`, `ExternalIdentityUnlinked` and the equipment events. If your application wrote one of them, do not remove the type, its registration or its projection code.
4. **Another store starts empty.** A change of `Stack:EventStore` or of the database of the views does not move data.
   When only the views get a new, empty database, they are built again from the events.
   When you change `Stack:EventStore`, the events are not copied, and the stored grains and views still belong to the old events. Keep the data you need, and start with empty stores for the grains and the views too.
5. **Azure.** `aspire deploy` creates its own resources. It does not take over what the earlier files under `infrastructure` created.
6. **AWS.** A stack that was deployed without RDS encryption gets **a new, empty RDS instance**. For a Decider stack that was deployed with the login, in `dev` the RDS instance of the login is deleted with its accounts.
   Read `infrastructure/README.md` first.

## Verification

Template CI covers packing, installation, generation, restore, build and tests, the files that `aspire publish` writes, and the output of the CDK applications.

- **Local run.** All five templates were generated, built, tested and started with Aspire on macOS, each with the React and with the Blazor pages.
  The API, the command line client and the pages were exercised. The three Azure templates used the local emulators with two sets of services:
  Cosmos DB for events and grains, and PostgreSQL with Azure Storage and Queue Storage. After a restart their data and views were still there.
  The Event Hubs emulator was used with `sekiban-dcb-orleans` only.
- **Azure.** `sekiban-dcb-decider` with React and the default services was deployed to West US 3 in both shapes. GitHub Actions deployed the shape `aca` twice, and no read or write failed during the update.
  The other Azure templates and other choices were not deployed to Azure.
- **AWS.** **The deployment to AWS was not run in a cloud account.** CI checks that the CDK applications produce their templates.
