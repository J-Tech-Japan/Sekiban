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

// Add Azure Storage emulator for Orleans
var storage = builder
    .AddAzureStorage("azurestorage")
    // Named data volume: tables, blobs and queues survive an AppHost restart.
    .RunAsEmulator(opt => opt.WithDataVolume());
var clusteringTable = storage.AddTables("DcbOrleansClusteringTable");
var grainTable = storage.AddTables("DcbOrleansGrainTable");
var grainStorage = storage.AddBlobs("DcbOrleansGrainState");
var queue = storage.AddQueues("DcbOrleansQueue");

// Add dedicated blob storage for MultiProjection snapshot offloading
var multiProjectionOffload = storage.AddBlobs("MultiProjectionOffload");

// Add PostgreSQL for event storage (optional - can use in-memory for development)
var postgresServer = builder
    .AddAzurePostgresFlexibleServer("dcbOrleansPostgres")
    .WithPasswordAuthentication()
    // Named data volume: events and users survive an AppHost restart. The generated password is kept
    // in the AppHost user secrets, so it stays the same across restarts and matches the volume.
    .RunAsContainer(container => container
        .WithDataVolume()
        .WithDbGate());

// Sekiban event store database
var postgres = postgresServer.AddDatabase("DcbPostgres");

// Materialized view database (kept separate from the event store so that the
// read-side schema can evolve without touching the source-of-truth event log).
var materializedViewPostgres = postgresServer.AddDatabase("DcbMaterializedViewPostgres");

// Configure Orleans
var orleans = builder
    .AddOrleans("default")
    .WithClustering(clusteringTable)
    .WithGrainStorage("Default", grainStorage)
    .WithGrainStorage("OrleansStorage", grainStorage)
    .WithGrainStorage("DcbOrleansGrainTable", grainTable)
    .WithStreaming(queue);

// Add the API Service
var apiService = builder
    .AddDotnetProject("apiservice", "../SekibanDcbDecider.ApiService/SekibanDcbDecider.ApiService.csproj", options => options.LaunchProfileName = "http")
    .WithHttpHealthCheck("/health", endpointName: "http")
    // Only connection strings. Aspire would also pass the database password in settings of its own.
    .WithReferenceEnvironment(ReferenceEnvironmentInjectionFlags.ConnectionString)
    .WithReference(orleans)
    .WithReference(postgres)
    .WithReference(materializedViewPostgres)
    .WithReference(multiProjectionOffload)
    .WaitFor(postgres)
    .WaitFor(materializedViewPostgres);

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
    var azure = AzureDeployment.Configure(builder, storage, postgresServer, apiService);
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
