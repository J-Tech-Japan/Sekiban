var builder = DistributedApplication.CreateBuilder(args);
var apiServicePort = ConfiguredPortResolver.Resolve(5141, "E2E_API_SERVICE_PORT", "API_SERVICE_PORT");
var webPort = ConfiguredPortResolver.Resolve(5180, "E2E_WEB_PORT");
var webNextPort = ConfiguredPortResolver.Resolve(3000, "E2E_WEBNEXT_PORT", "WEBNEXT_PORT");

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
    .AddPostgres("dcbOrleansPostgres")
    // .WithPgAdmin()
    // Named data volume: events and users survive an AppHost restart. The generated password is kept
    // in the AppHost user secrets, so it stays the same across restarts and matches the volume.
    .WithDataVolume()
    .WithDbGate();

// Sekiban event store database
var postgres = postgresServer.AddDatabase("DcbPostgres");

// Identity database (separate from Sekiban to avoid EnsureCreated conflicts)
var identityPostgres = postgresServer.AddDatabase("IdentityPostgres");

// Materialized view database (kept separate from the event store so that the
// read-side schema can evolve without touching the source-of-truth event log).
var materializedViewPostgres = postgresServer.AddDatabase("DcbMaterializedViewPostgres");

// Configure Orleans
var orleans = builder
    .AddOrleans("default")
    .WithClustering(clusteringTable)
    .WithGrainStorage("Default", grainStorage)
    .WithGrainStorage("OrleansStorage", grainStorage)
    .WithGrainStorage("dcb-orleans-queue", grainStorage)
    .WithGrainStorage("DcbOrleansGrainTable", grainTable)
    .WithStreaming(queue);

// Add the API Service
var apiService = builder
    .AddDotnetProject("apiservice", "../SekibanDcbDecider.ApiService/SekibanDcbDecider.ApiService.csproj", options => options.LaunchProfileName = "http")
    .WithHttpHealthCheck("/health", endpointName: "http")
    .WithReference(orleans)
    .WithReference(postgres)
    .WithReference(identityPostgres)
    .WithReference(materializedViewPostgres)
    .WithReference(multiProjectionOffload)
    .WaitFor(postgres)
    .WaitFor(identityPostgres)
    .WaitFor(materializedViewPostgres)
    .WithEndpoint("http", endpoint =>
    {
        endpoint.Port = apiServicePort;
        endpoint.TargetPort = apiServicePort;
        endpoint.UriScheme = "http";
        endpoint.IsProxied = false;
    })
    .WithEnvironment("ASPNETCORE_URLS", "http://127.0.0.1:" + apiServicePort);

// Add the Web frontend
builder
    .AddDotnetProject("webfrontend", "../SekibanDcbDecider.Web/SekibanDcbDecider.Web.csproj", options => options.LaunchProfileName = "http")
    .WithExternalHttpEndpoints()
    .WithReference(apiService)
    .WaitFor(apiService)
    .WithEndpoint("http", endpoint =>
    {
        endpoint.Port = webPort;
        endpoint.TargetPort = webPort;
        endpoint.UriScheme = "http";
        endpoint.IsProxied = false;
    })
    .WithEnvironment("ASPNETCORE_URLS", "http://127.0.0.1:" + webPort);

// Add the Next.js Web frontend (uses tRPC as BFF within Next.js)
builder
    .AddJavaScriptApp("webnext", "../SekibanDcbDecider.WebNext")
    .WithHttpEndpoint(port: webNextPort, env: "PORT")
    .WithExternalHttpEndpoints()
    .WithEnvironment("API_BASE_URL", apiService.GetEndpoint("http"))
    .WaitFor(apiService);

builder.Build().Run();
