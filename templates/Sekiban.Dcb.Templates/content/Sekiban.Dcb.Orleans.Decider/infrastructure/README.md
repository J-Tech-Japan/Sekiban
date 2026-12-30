# Deployment prerequisites

> **Azure:** the files in `infrastructure/azure_*` still configure a .NET 10 runtime. Change it to .NET 11 before you use them, or this application does not start there.

The API builds its lists in a PostgreSQL database and does not start without one. These files use Cosmos DB for the events and create no PostgreSQL server. Create one yourself and supply its connection string as `ConnectionStrings__DcbMaterializedViewPostgres` from a secret store: an App Service Key Vault reference or a Container Apps secret reference. When the events are stored in PostgreSQL (`Sekiban__Database=postgres`), the setting is optional: the API then creates a second database on that server.

The application has no login. Everybody who reaches it can read and change everything, so restrict who reaches it, for example with access restrictions for IP addresses, before you deploy.

Azure deployments default to Production. Sample users are created only in Development. Register the first administrator on the page "Users".
