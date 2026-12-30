using Sekiban.Dcb.Orleans.ServiceId;
using System.Net;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Dcb.EventSource;
using Orleans.Configuration;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Runtime.Hosting;
using Orleans.Storage;
using Npgsql;
using Scalar.AspNetCore;
using Sekiban.Dcb.Capabilities;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.CosmosDb;
using Sekiban.Dcb.Postgres;
using Sekiban.Dcb.Sqlite;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.BlobStorage.AzureStorage;
using Sekiban.Dcb.ColdEvents;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.ServiceId;
using Dcb.EventSource.MaterializedViews;
using Dapper;
using SekibanDcbDecider.ApiService.Endpoints;
using SekibanDcbDecider.ApiService;
using SekibanDcbDecider.ApiService.Exceptions;
using SekibanDcbDecider.ApiService.Health;
using SekibanDcbDecider.ApiService.Realtime;
using SekibanDcbDecider.ApiService.Users;
using SekibanDcbDecider.ApiService.Views;

// Map snake_case Postgres columns onto PascalCase row properties when Dapper hydrates rows
// returned from the materialized view tables.
DefaultTypeMap.MatchNamesWithUnderscores = true;

const string InMemoryStreamsConfigKey = "Orleans:UseInMemoryStreams";
const string InMemoryGrainStorageConfigKey = "Orleans:UseInMemoryGrainStorage";
const string EnsurePostgresDatabaseExistsConfigKey = "Postgres:EnsureDatabaseExists";
const string PubSubStoreName = "PubSubStore";

var builder = WebApplication.CreateBuilder(args);
// This identity partitions all event, projection and MV data. Keep it stable once data exists.
// Use a distinct identity for each application sharing storage in a multi-service deployment.
const string defaultServiceId = "sekiban-app";
var serviceId = ServiceIdentity.Resolve(builder.Configuration, defaultServiceId);

// Configure logging to suppress Azure Storage warnings in development
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddFilter("Azure.Core", LogLevel.Error);
    builder.Logging.AddFilter("Azure.Storage", LogLevel.Error);
    builder.Logging.AddFilter("Orleans.AzureUtils", LogLevel.Error);
}

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();

// Add services to the container.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<RetryableProjectionExceptionHandler>();

// Add global exception handler
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

var eventStoreConnectionString = builder.Configuration.GetConnectionString("DcbPostgres");
if (builder.Configuration.GetValue<bool>(EnsurePostgresDatabaseExistsConfigKey) &&
    !string.IsNullOrWhiteSpace(eventStoreConnectionString))
{
    await PostgresDatabase.EnsureExistsAsync(eventStoreConnectionString);
}

// The lists of the application are materialized views in PostgreSQL, whatever the event store is.
var viewConnectionString = ViewDatabase.ResolveConnectionString(builder.Configuration, eventStoreConnectionString);
await PostgresDatabase.EnsureExistsAsync(viewConnectionString);
builder.Configuration[$"ConnectionStrings:{ViewDatabase.ConnectionName}"] = viewConnectionString;

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Determine clustering type from configuration
var orleansClusterType = builder.Configuration["ORLEANS_CLUSTERING_TYPE"]?.ToLower() ?? "azurestorage";
var orleansGrainType = builder.Configuration["ORLEANS_GRAIN_DEFAULT_TYPE"]?.ToLower() ?? "blob";
var orleansQueueType = builder.Configuration["ORLEANS_QUEUE_TYPE"]?.ToLower() ?? "azurestorage";
var useInMemoryStreams = builder.Configuration.GetValue<bool>(InMemoryStreamsConfigKey);
var useInMemoryGrainStorage = builder.Configuration.GetValue<bool>(InMemoryGrainStorageConfigKey);

// Add Azure Storage clients for Orleans (Aspire's WithReference(orleans).WithClustering(...)
// injects connection strings and expects a keyed TableServiceClient — even in development —
// so always register unless we are clustering through Cosmos DB).
if (orleansClusterType != "cosmos")
{
    builder.AddKeyedAzureTableServiceClient("DcbOrleansClusteringTable");
}

// Table/blob clients for grain storage (used for checkpointer, PubSub, etc.).
// These keyed clients must be registered whenever the AppHost wires the matching Aspire resources,
// even when development overrides switch the silo to in-memory storage.
if (orleansGrainType != "cosmos")
{
    builder.AddKeyedAzureTableServiceClient("DcbOrleansGrainTable");
    builder.AddKeyedAzureBlobServiceClient("DcbOrleansGrainState");
}

// Blob storage for projection offload (always needed)
builder.AddKeyedAzureBlobServiceClient("MultiProjectionOffload");

// Queue client only when using Azure Storage queues. Required even with in-memory streams,
// because Aspire's WithStreaming(queue) still injects the queue connection string.
if (orleansQueueType != "eventhub")
{
    builder.AddKeyedAzureQueueServiceClient("DcbOrleansQueue");
}
// Note: Orleans handles EventHub connection directly via AddEventHubStreams
// No need to register Aspire EventHub clients (they add health checks that require extra config)

var databaseType = builder.Configuration.GetSection("Sekiban").GetValue<string>("Database")?.ToLower();

Console.WriteLine($"[Orleans Config] ClusterType: {orleansClusterType}, GrainType: {orleansGrainType}, QueueType: {orleansQueueType}, InMemoryStreams: {useInMemoryStreams}, InMemoryGrainStorage: {useInMemoryGrainStorage}");

if (useInMemoryGrainStorage)
{
    builder.UseOrleans(siloBuilder =>
    {
        ConfigureClusterOptions(siloBuilder, builder.Configuration);
        // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
        siloBuilder.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));
        ConfigureEndpoints(siloBuilder, builder.Environment);
        ConfigureClusteringAndStorage(siloBuilder, builder.Configuration, builder.Environment);
        ConfigureStreaming(siloBuilder, builder.Configuration, orleansQueueType);
        ConfigureGrainStorage(siloBuilder, builder.Configuration);
        ConfigureOrleansServices(siloBuilder, builder.Environment, databaseType, builder.Configuration);
    });
}
else
{
    // Configure Orleans
    builder.Host.UseOrleans((context, siloBuilder) =>
    {
        ConfigureClusterOptions(siloBuilder, context.Configuration);
        // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
        siloBuilder.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));

        // Configure endpoints for Azure Container Apps (non-development environments)
        ConfigureEndpoints(siloBuilder, context.HostingEnvironment);

        ConfigureClusteringAndStorage(siloBuilder, context.Configuration, context.HostingEnvironment);
        ConfigureStreaming(siloBuilder, context.Configuration, orleansQueueType);
        ConfigureGrainStorage(siloBuilder, context.Configuration);
        ConfigureOrleansServices(siloBuilder, context.HostingEnvironment, databaseType, context.Configuration);
    });
}

// Readiness checks: Orleans cluster membership, and the first build of the materialized views
builder.Services.AddHealthChecks()
    .AddCheck<OrleansHealthCheck>("orleans", tags: ["ready"])
    .AddCheck<ViewsHealthCheck>("views", tags: ["ready"]);

var domainTypes = DomainType.GetDomainTypes();
builder.Services.AddSingleton(domainTypes);

// Register native runtime abstraction interfaces
builder.Services.AddSekibanDcbNativeRuntime();
builder.Services.AddSekibanDcbColdEventDefaults();

// Configure database storage based on configuration
// This comes before every service that reads events: hosted services start in the order of their registration,
// and the storage creates its tables when it starts.
string? configuredDatabasePath = null;
if (databaseType == "cosmos")
{
    // CosmosDB settings - Aspire will automatically provide CosmosClient if configured.
    //
    // RollForward is the right policy for a NEW deployment. Cosmos writes events and tag rows in two
    // phases, and when the tag phase fails in-process, RollForward retries it instead of deleting the
    // events it already wrote (the Compatible default deletes them, and multi-projections may already
    // have read them). The library keeps Compatible as its default only so that upgrading a package
    // cannot change an existing deployment's behavior; a template generates a new one.
    //
    // It does NOT close the crash window: a crash is not an in-process failure, so it can still leave an
    // event durable with no tag rows — visible to all-events reads, invisible to tag-scoped ones. Only a
    // repair pass closes that. See docs/dcb_llm/11_storage_providers.md (Consistency Contract).
    builder.Services.AddSekibanDcbCosmosDbWithAspire(options =>
        options.WriteFailurePolicy = CosmosWriteFailurePolicy.RollForward);

    // Two recovery surfaces exist for that window, and both are opt-in registrations this template
    // deliberately does not make: a repair service (operator-triggered, dry-run by default) that rebuilds
    // the missing tag rows, and a sweep that runs it automatically over a recent window — eventual repair
    // that does not gate tag readers. Nothing should start scanning your containers because a template
    // generated it, so enable them yourself, once you have read what they do and do not promise.
    // Registration and options: docs/dcb_llm/11_storage_providers.md (Consistency Contract).
    builder.Services.AddSingleton<IMultiProjectionStateStore, Sekiban.Dcb.CosmosDb.CosmosMultiProjectionStateStore>();
}
else if (databaseType == "sqlite")
{
    configuredDatabasePath = Path.Combine(Directory.GetCurrentDirectory(), "events.db");
    builder.Services.AddSekibanDcbSqlite(configuredDatabasePath);
}
else
{
    builder.Services.AddSingleton<IEventStore, PostgresEventStore>();
    builder.Services.AddSekibanDcbPostgresWithAspire();
    builder.Services.AddSingleton<IMultiProjectionStateStore, Sekiban.Dcb.Postgres.PostgresMultiProjectionStateStore>();
}

// Materialized views: the lists of rooms, reservations, approval requests, users, classrooms, students and enrollments
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.ServiceId = serviceId;
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromMilliseconds(200);
    // An event enters a view when it is older than this window. A larger window tolerates slower commits,
    // but a list that waits for the result of a command answers later.
    options.SafeWindowMs = builder.Configuration.GetValue("MaterializedView:SafeWindowMs", 1000);
});
builder.Services.AddMaterializedView<MeetingRoomMvV1>();
builder.Services.AddMaterializedView<UserDirectoryMvV1>();
builder.Services.AddMaterializedView<ClassRoomEnrollmentMvV1>();
builder.Services.AddSekibanDcbMaterializedViewPostgres(
    builder.Configuration,
    connectionStringName: ViewDatabase.ConnectionName,
    registerHostedWorker: false);
builder.Services.AddSekibanDcbMaterializedViewOrleans();
builder.Services.AddSingleton<ViewReader>();

// The weather sample shows the unsafe window view: new events are visible at once, and the runtime moves them
// to the safe table later.
builder.Services.AddSekibanDcbUnsafeWindowMv<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
    builder.Configuration,
    connectionStringName: ViewDatabase.ConnectionName);

if (TemplateEnvironment.IsDevelopment(builder.Environment.EnvironmentName))
    builder.Services.AddHostedService<SampleUsers>();

builder.Services.AddSingleton<SseTopicHub>();
builder.Services.AddHostedService<OrleansStreamEventRouter>();

builder.Services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddTransient<NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddSingleton<IStreamDestinationResolver>(sp =>
    new DefaultOrleansStreamDestinationResolver("EventStreamProvider", "AllEvents", Guid.Empty,
        sp.GetRequiredService<IServiceIdProvider>()));
builder.Services.AddSingleton<IEventSubscriptionResolver>(sp =>
    new DefaultOrleansEventSubscriptionResolver("EventStreamProvider", "AllEvents", Guid.Empty));
builder.Services.AddSingleton<IEventPublisher, OrleansEventPublisher>();
builder.Services.AddSingleton<IBlobStorageSnapshotAccessor>(sp =>
{
    var blobServiceClient = sp.GetRequiredKeyedService<BlobServiceClient>("MultiProjectionOffload");
    return new AzureBlobStorageSnapshotAccessor(blobServiceClient, "multiprojection-snapshot-offload");
});
builder.Services.AddTransient<ISekibanExecutor, OrleansDcbExecutor>();
builder.Services.AddScoped<IActorObjectAccessor, OrleansActorObjectAccessor>();

// Add CORS services
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (TemplateEnvironment.IsDevelopment(builder.Environment.EnvironmentName))
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
    });
});

// Fail-closed startup guard: in Production, refuses to start on a testing executor (always — no override) or a
// Volatile/Unknown store (Volatile authorisable by name via AllowVolatileStorageInProduction, storage only).
// Development only logs the banner. Must come AFTER the Sekiban registrations. Contract:
// https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md
builder.Services.AddSekibanDcbProductionGuard();

// Storage registrations may supply the legacy provider: replace them after ALL storage registrations.
ServiceIdentity.Register(builder.Services, serviceId);

var app = builder.Build();

// Log startup configuration
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
startupLogger.LogInformation("Database type: {DatabaseType}", databaseType ?? "postgres");
if (configuredDatabasePath is not null)
    startupLogger.LogInformation("SQLite database path: {DatabasePath}", configuredDatabasePath);

var apiRoute = app.MapGroup("/api")
    .AddEndpointFilter<QueryParameterValidationFilter>();

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseCors();

// Map endpoints
apiRoute.MapStudentEndpoints();
apiRoute.MapClassRoomEndpoints();
apiRoute.MapEnrollmentEndpoints();
apiRoute.MapWeatherEndpoints();
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapProjectionEndpoints();
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapDebugEndpoints();
apiRoute.MapRoomEndpoints();
apiRoute.MapReservationEndpoints();
apiRoute.MapApprovalEndpoints();
apiRoute.MapUserDirectoryEndpoints();
apiRoute.MapViewStatusEndpoints();
apiRoute.MapStreamEndpoints();
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapTestDataEndpoints();

apiRoute.MapWeatherUnsafeWindowEndpoints();

app.MapDefaultEndpoints();

app.Run();

// ============================================================================
// Orleans Configuration Functions
// ============================================================================

void ConfigureClusteringAndStorage(ISiloBuilder siloBuilder, IConfiguration configuration, IHostEnvironment environment)
{
    var cosmosConnection = configuration.GetConnectionString("OrleansCosmos");

    if (!string.IsNullOrWhiteSpace(cosmosConnection))
    {
        ConfigureCosmosOrleans(siloBuilder, cosmosConnection, configuration);
        return;
    }

    // Development or Azure Storage mode
    ConfigureLocalOrleans(siloBuilder, environment, configuration);
}

void ConfigureClusterOptions(ISiloBuilder siloBuilder, IConfiguration configuration)
{
    var orleansSection = configuration.GetSection("Orleans");
    var clusterId = orleansSection["ClusterId"];
    var serviceId = orleansSection["ServiceId"];

    if (string.IsNullOrEmpty(clusterId) && string.IsNullOrEmpty(serviceId))
    {
        return;
    }

    siloBuilder.Configure<ClusterOptions>(options =>
    {
        if (!string.IsNullOrEmpty(clusterId))
        {
            options.ClusterId = clusterId;
            Console.WriteLine($"[Orleans] ClusterId: {clusterId}");
        }
        if (!string.IsNullOrEmpty(serviceId))
        {
            options.ServiceId = serviceId;
            Console.WriteLine($"[Orleans] ServiceId: {serviceId}");
        }
    });
}

void ConfigureCosmosOrleans(ISiloBuilder siloBuilder, string cosmosConnection, IConfiguration configuration)
{
    Console.WriteLine("[Orleans] Using Cosmos clustering");
    var endpointPart = cosmosConnection.Split(';').FirstOrDefault(p => p.StartsWith("AccountEndpoint"));
    Console.WriteLine($"[Orleans] Cosmos endpoint: {endpointPart}");

    siloBuilder.UseCosmosClustering(options =>
    {
        options.ConfigureCosmosClient(cosmosConnection);
        options.IsResourceCreationEnabled = true;
    });

    // Azure Container Apps creates new containers on each deploy,
    // old silo entries remain in Cosmos DB membership table causing restart loops
    siloBuilder.Configure<ClusterMembershipOptions>(options =>
    {
        options.DefunctSiloExpiration = TimeSpan.FromMinutes(5);
        options.DefunctSiloCleanupPeriod = TimeSpan.FromMinutes(1);
        options.NumMissedTableIAmAliveLimit = 2;
    });

    siloBuilder.UseCosmosReminderService(options =>
    {
        options.ConfigureCosmosClient(cosmosConnection);
        options.IsResourceCreationEnabled = true;
    });

    // Configure Cosmos grain storage
    void AddCosmosStore(string name)
    {
        siloBuilder.AddCosmosGrainStorage(name, options =>
        {
            options.ConfigureCosmosClient(cosmosConnection);
            options.IsResourceCreationEnabled = true;
        });
    }

    siloBuilder.AddCosmosGrainStorageAsDefault(options =>
    {
        options.ConfigureCosmosClient(cosmosConnection);
        options.IsResourceCreationEnabled = true;
    });

    foreach (var store in new[] { "OrleansStorage", "dcb-orleans-queue", "DcbOrleansGrainTable", "EventStreamProvider" })
    {
        AddCosmosStore(store);
    }

    // PubSubStore for Cosmos is registered conditionally based on stream type
    // (in-memory streams use MemoryGrainStorage, others use Cosmos)
    var useInMemoryStreams = configuration.GetValue<bool>(InMemoryStreamsConfigKey);
    if (!useInMemoryStreams)
    {
        AddCosmosStore(PubSubStoreName);
    }
}

void ConfigureLocalOrleans(ISiloBuilder siloBuilder, IHostEnvironment environment, IConfiguration configuration)
{
    var useInMemoryGrainStorage = configuration.GetValue<bool>(InMemoryGrainStorageConfigKey);

    if (environment.IsDevelopment())
    {
        Console.WriteLine("[Orleans] Using LocalhostClustering (Development mode)");
        siloBuilder.UseLocalhostClustering();
    }
    else
    {
        Console.WriteLine("[Orleans] Using Azure Table Storage clustering");
        siloBuilder.UseAzureStorageClustering(options =>
        {
            options.Configure<IServiceProvider>((opt, sp) =>
            {
                opt.TableServiceClient = sp.GetKeyedService<TableServiceClient>("DcbOrleansClusteringTable") ??
                    throw new InvalidOperationException("Required storage client for ConnectionStrings:DcbOrleansClusteringTable was not resolved.");
            });
        });
    }

    if (useInMemoryGrainStorage)
    {
        Console.WriteLine("[Orleans] Using in-memory grain storage");
        AddCompatibleMemoryGrainStorageAsDefault(siloBuilder);
        foreach (var store in new[] { "OrleansStorage", "dcb-orleans-queue", "DcbOrleansGrainTable", "EventStreamProvider", PubSubStoreName })
        {
            AddCompatibleMemoryGrainStorage(siloBuilder, store);
        }
        return;
    }

    // Configure Azure Storage grain storage
    siloBuilder.AddAzureBlobGrainStorageAsDefault(options =>
    {
        options.Configure<IServiceProvider>((opt, sp) =>
        {
            opt.BlobServiceClient = sp.GetKeyedService<BlobServiceClient>("DcbOrleansGrainState") ??
                throw new InvalidOperationException("Required storage client for ConnectionStrings:DcbOrleansGrainState was not resolved.");
            opt.ContainerName = "sekiban-grainstate";
        });
    });

    void AddBlobStore(string name)
    {
        siloBuilder.AddAzureBlobGrainStorage(name, options =>
        {
            options.Configure<IServiceProvider>((opt, sp) =>
            {
                opt.BlobServiceClient = sp.GetKeyedService<BlobServiceClient>("DcbOrleansGrainState") ??
                    throw new InvalidOperationException("Required storage client for ConnectionStrings:DcbOrleansGrainState was not resolved.");
                opt.ContainerName = "sekiban-grainstate";
            });
        });
    }

    void AddTableStore(string name)
    {
        siloBuilder.AddAzureTableGrainStorage(name, options =>
        {
            options.Configure<IServiceProvider>((opt, sp) =>
            {
                opt.TableServiceClient = sp.GetKeyedService<TableServiceClient>("DcbOrleansGrainTable") ??
                    throw new InvalidOperationException("Required storage client for ConnectionStrings:DcbOrleansGrainTable was not resolved.");
            });
        });
    }

    AddBlobStore("OrleansStorage");
    AddBlobStore("dcb-orleans-queue");
    AddTableStore("DcbOrleansGrainTable");
    AddTableStore("EventStreamProvider");

    // PubSubStore is registered conditionally based on stream type
    // (in-memory streams use MemoryGrainStorage, others use Azure Table)
    var useInMemoryStreams = configuration.GetValue<bool>(InMemoryStreamsConfigKey);
    if (!useInMemoryStreams)
    {
        AddTableStore(PubSubStoreName);
    }
}

void ConfigureStreaming(ISiloBuilder siloBuilder, IConfiguration configuration, string queueType)
{
    var useInMemoryStreams = configuration.GetValue<bool>(InMemoryStreamsConfigKey);

    if (useInMemoryStreams)
    {
        ConfigureInMemoryStreams(siloBuilder);
    }
    else if (queueType == "eventhub")
    {
        ConfigureEventHubStreams(siloBuilder, configuration);
    }
    else
    {
        ConfigureAzureQueueStreams(siloBuilder);
    }
}

void ConfigureInMemoryStreams(ISiloBuilder siloBuilder)
{
    Console.WriteLine("[Orleans] Using in-memory streams");

    void AddMemoryStream(string name)
    {
        siloBuilder.AddMemoryStreams(name, configurator =>
        {
            configurator.ConfigurePartitioning(8);
            configurator.ConfigurePullingAgent(options =>
            {
                options.Configure(opt =>
                {
                    opt.GetQueueMsgsTimerPeriod = TimeSpan.FromMilliseconds(100);
                    opt.BatchContainerBatchSize = 100;
                });
            });
        });
    }

    AddMemoryStream("EventStreamProvider");
    AddMemoryStream("DcbOrleansQueue");
    AddCompatibleMemoryGrainStorage(siloBuilder, PubSubStoreName);
}

void ConfigureEventHubStreams(ISiloBuilder siloBuilder, IConfiguration configuration)
{
    Console.WriteLine("[Orleans] Using Event Hub streams");
    var eventHubConnection = configuration.GetConnectionString("OrleansEventHub") ??
        throw new InvalidOperationException("Required setting ConnectionStrings:OrleansEventHub is missing.");
    var eventHubName = configuration["ORLEANS_QUEUE_EVENTHUB_NAME"] ??
        throw new InvalidOperationException("Required setting ORLEANS_QUEUE_EVENTHUB_NAME is missing.");
    var tableConnection = configuration.GetConnectionString("DcbOrleansGrainTable") ??
        throw new InvalidOperationException("Required setting ConnectionStrings:DcbOrleansGrainTable is missing.");

    void AddEventHubStream(string name, string checkpointTable)
    {
        siloBuilder.AddEventHubStreams(name, configurator =>
        {
            configurator.ConfigureEventHub(ob => ob.Configure(options =>
            {
                options.ConfigureEventHubConnection(eventHubConnection, eventHubName, "$Default");
            }));
            configurator.UseAzureTableCheckpointer(ob => ob.Configure(cp =>
            {
                cp.TableName = checkpointTable;
                cp.PersistInterval = TimeSpan.FromSeconds(10);
                cp.TableServiceClient = new TableServiceClient(tableConnection);
            }));
        });
    }

    AddEventHubStream("EventStreamProvider", "EventHubCheckpointsEventStreamsProvider");
    AddEventHubStream("DcbOrleansQueue", "EventHubCheckpointsOrleansSekibanQueue");
}

void ConfigureAzureQueueStreams(ISiloBuilder siloBuilder)
{
    Console.WriteLine("[Orleans] Using Azure Queue streams");

    void AddQueueStream(string name, List<string> queueNames)
    {
        siloBuilder.AddAzureQueueStreams(name, configurator =>
        {
            configurator.ConfigureAzureQueue(options =>
            {
                options.Configure<IServiceProvider>((queueOptions, sp) =>
                {
                    queueOptions.QueueServiceClient = sp.GetKeyedService<QueueServiceClient>("DcbOrleansQueue") ??
                        throw new InvalidOperationException("Required storage client for ConnectionStrings:DcbOrleansQueue was not resolved.");
                    queueOptions.QueueNames = queueNames;
                    queueOptions.MessageVisibilityTimeout = TimeSpan.FromMinutes(2);
                });
            });
            configurator.Configure<HashRingStreamQueueMapperOptions>(ob => ob.Configure(o => o.TotalQueueCount = 3));
            configurator.ConfigurePullingAgent(ob => ob.Configure(opt =>
            {
                opt.GetQueueMsgsTimerPeriod = TimeSpan.FromMilliseconds(1000);
                opt.BatchContainerBatchSize = 256;
                opt.StreamInactivityPeriod = TimeSpan.FromMinutes(10);
            }));
            configurator.ConfigureCacheSize(8192);
        });
    }

    AddQueueStream("EventStreamProvider", ["dcborleans-eventstreamprovider-0", "dcborleans-eventstreamprovider-1", "dcborleans-eventstreamprovider-2"]);
    AddQueueStream("DcbOrleansQueue", ["dcborleans-queue-0", "dcborleans-queue-1", "dcborleans-queue-2"]);
}

void ConfigureGrainStorage(ISiloBuilder siloBuilder, IConfiguration configuration)
{
    // Grain storage is configured in ConfigureCosmosOrleans or ConfigureLocalOrleans
    // This function is kept for future extensibility
}

void AddCompatibleMemoryGrainStorage(ISiloBuilder siloBuilder, string providerName)
{
    siloBuilder.ConfigureServices(services =>
    {
        services.AddGrainStorage<CompatibleMemoryGrainStorage>(
            providerName,
            static (serviceProvider, name) => new CompatibleMemoryGrainStorage(
                MemoryGrainStorageFactory.Create(serviceProvider, name)));
    });
}

void AddCompatibleMemoryGrainStorageAsDefault(ISiloBuilder siloBuilder) =>
    AddCompatibleMemoryGrainStorage(siloBuilder, "Default");

void ConfigureOrleansServices(ISiloBuilder siloBuilder, IHostEnvironment environment, string? databaseType, IConfiguration configuration)
{
    siloBuilder.ConfigureServices(services =>
    {
        services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();

        if (environment.IsDevelopment())
        {
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics,
                Sekiban.Dcb.MultiProjections.RecordingMultiProjectionEventStatistics>();
        }
        else
        {
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics,
                Sekiban.Dcb.MultiProjections.NoOpMultiProjectionEventStatistics>();
        }

        var dynamicOptions = new GeneralMultiProjectionActorOptions
        {
            SafeWindowMs = databaseType == "sqlite" ? 5000 : 20000,
            EnableDynamicSafeWindow = databaseType != "sqlite" && !configuration.GetValue<bool>(InMemoryStreamsConfigKey),
            MaxExtraSafeWindowMs = 30000,
            LagEmaAlpha = 0.3,
            LagDecayPerSecond = 0.98,
            // A query during catch-up waits at most 5 s, then gets 503 + Retry-After (below the web front ends' 10 s attempt timeout).
            FirstQueryCatchUpMaxWaitMs = 5000
        };
        services.AddTransient(_ => dynamicOptions);
    });
}

void ConfigureEndpoints(ISiloBuilder siloBuilder, IHostEnvironment environment)
{
    // In development, Orleans uses localhost clustering which handles endpoints automatically
    if (environment.IsDevelopment())
    {
        Console.WriteLine("[Orleans] Development mode - using default endpoint configuration");
        return;
    }

    // For Azure Container Apps, configure explicit endpoints
    // These ports must match the additionalPortMappings in the Bicep configuration
    const int siloPort = 11111;
    const int gatewayPort = 30000;
    var advertisedIp = GetPrivateIpAddress();

    Console.WriteLine($"[Orleans] Configuring endpoints - SiloPort: {siloPort}, GatewayPort: {gatewayPort}, AdvertisedIP: {advertisedIp}");

    siloBuilder.Configure<Orleans.Configuration.EndpointOptions>(options =>
    {
        options.SiloPort = siloPort;
        options.GatewayPort = gatewayPort;
        options.AdvertisedIPAddress = advertisedIp;
        // Listen on all interfaces
        options.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, siloPort);
        options.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, gatewayPort);
    });
}

// Helper method to get private IP address for Azure Container Apps
static IPAddress GetPrivateIpAddress()
{
    // Get the first non-loopback IPv4 address
    var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
    foreach (var ip in host.AddressList)
    {
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !IPAddress.IsLoopback(ip))
        {
            return ip;
        }
    }

    // Last resort: return loopback
    return IPAddress.Loopback;
}
