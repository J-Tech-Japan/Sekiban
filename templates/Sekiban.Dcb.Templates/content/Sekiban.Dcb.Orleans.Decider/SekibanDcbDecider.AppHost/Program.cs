using Aspire.Hosting.Dotnet;
//#if (react)
using Aspire.Hosting.JavaScript;
//#endif
using SekibanDcbDecider.AppHost;

var builder = DistributedApplication.CreateBuilder(args);
var apiServicePort = ConfiguredPortResolver.Resolve(5141, "E2E_API_SERVICE_PORT", "API_SERVICE_PORT");
//#if (blazor)
var webPort = ConfiguredPortResolver.Resolve(5180, "E2E_WEB_PORT");
//#endif
//#if (react)
var webNextPort = ConfiguredPortResolver.Resolve(3000, "E2E_WEBNEXT_PORT", "WEBNEXT_PORT");
//#endif

// Azure Storage: large snapshots, and what the section "Stack" needs (see Stack.cs)
var storage = builder
    .AddAzureStorage("azurestorage")
    // Named data volume: tables, blobs and queues survive an AppHost restart.
    .RunAsEmulator(opt => opt.WithDataVolume());
var multiProjectionOffload = storage.AddBlobs("MultiProjectionOffload");

//#if (sqlserver)
// SQL Server: the materialized views. They are apart from the events, so they can be built again at any time.
var sqlServer = builder
    .AddAzureSqlServer("dcbOrleansSqlServer")
    // Named data volume: the data survives an AppHost restart. The generated password is kept in the
    // AppHost user secrets, so it stays the same across restarts and matches the volume.
    .RunAsContainer(container => container.WithDataVolume());
var materializedViews = sqlServer.AddDatabase("DcbMaterializedViewSqlServer");
//#else
// PostgreSQL: the materialized views, and the events with Stack:EventStore=postgres
var postgresServer = builder
    .AddAzurePostgresFlexibleServer("dcbOrleansPostgres")
    // The name cannot be changed after the first deployment, so it is fixed and not generated.
    .WithPasswordAuthentication(userName: builder.AddParameter("dcbOrleansPostgres-username", "sekiban"))
    // Named data volume: the data survives an AppHost restart. The generated password is kept
    // in the AppHost user secrets, so it stays the same across restarts and matches the volume.
    .RunAsContainer(container => container
        .WithDataVolume()
        .WithDbGate());

// Materialized view database (kept separate from the event store so that the
// read-side schema can evolve without touching the source-of-truth event log).
var materializedViews = postgresServer.AddDatabase("DcbMaterializedViewPostgres");
//#endif

// Add the API Service
var apiService = builder
    .AddDotnetProject("apiservice", "../SekibanDcbDecider.ApiService/SekibanDcbDecider.ApiService.csproj", options => options.LaunchProfileName = "http")
    // Requests reach a new instance only after /health answers 200.
    .WithHttpProbe(ProbeType.Readiness, "/health", timeoutSeconds: 5, endpointName: "http")
    // Only connection strings. Aspire would also pass the database password in settings of its own.
    .WithReferenceEnvironment(ReferenceEnvironmentInjectionFlags.ConnectionString)
    .WithReference(materializedViews)
    .WithReference(multiProjectionOffload)
    .WaitFor(materializedViews);
//#if (sqlserver)
var stack = Stack.AddTo(apiService, storage);
//#else
var stack = Stack.AddTo(apiService, postgresServer, storage);
//#endif

//#if (blazor)
// The pages: Blazor Server. The browser calls only this application, and its server calls the API.
var web = builder
    .AddDotnetProject("webfrontend", "../SekibanDcbDecider.Web/SekibanDcbDecider.Web.csproj", options => options.LaunchProfileName = "http")
    .WithExternalHttpEndpoints()
    .WithReference(apiService)
    .WaitFor(apiService);

//#endif
//#if (react)
// The pages: Next.js. The browser calls only this application, and its server calls the API.
var webNext = builder
    .AddNextJsApp("webnext", "../SekibanDcbDecider.WebNext")
    .WithHttpEndpoint(port: builder.ExecutionContext.IsRunMode ? webNextPort : null, env: "PORT")
    .WithExternalHttpEndpoints()
    .WithEnvironment("API_BASE_URL", apiService.GetEndpoint("http"))
    .WaitFor(apiService);

//#endif
if (builder.ExecutionContext.IsRunMode)
{
    UseFixedPort(apiService, apiServicePort);
    //#if (blazor)
    UseFixedPort(web, webPort);
    //#endif
}
else
{
    //#if (sqlserver)
    var azure = AzureDeployment.Configure(builder, storage, sqlServer, stack, apiService);
    //#else
    var azure = AzureDeployment.Configure(builder, storage, postgresServer, stack, apiService);
    //#endif
    //#if (blazor)
    azure.AddPages(web);
    //#endif
    //#if (react)
    azure.AddPages(webNext);
    //#endif
}

builder.Build().Run();

static void UseFixedPort(IResourceBuilder<DotnetProjectResource> project, int port) =>
    project
        .WithEndpoint("http", endpoint =>
        {
            endpoint.Port = port;
            endpoint.TargetPort = port;
            endpoint.UriScheme = "http";
            endpoint.IsProxied = false;
        })
        .WithEnvironment("ASPNETCORE_URLS", "http://127.0.0.1:" + port);
