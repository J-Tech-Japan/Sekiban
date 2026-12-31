using Sekiban.Dcb.Orleans.ServiceId;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Dcb.EventSource;
using Orleans.Configuration;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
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
//#if (sqlserver)
using Sekiban.Dcb.MaterializedView.SqlServer;
//#else
using Sekiban.Dcb.MaterializedView.Postgres;
//#endif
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

// Map snake_case columns onto PascalCase row properties when Dapper hydrates rows
// returned from the materialized view tables.
DefaultTypeMap.MatchNamesWithUnderscores = true;
//#if (sqlserver)
SqlServerTypes.Register();
SqlMapper.AddTypeHandler(new SqlServerDate());
//#endif

const string EnsurePostgresDatabaseExistsConfigKey = "Postgres:EnsureDatabaseExists";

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

//#if (sqlserver)
// The lists of the application are materialized views in SQL Server, whatever the event store is.
await SqlServerDatabase.EnsureExistsAsync(ViewDatabase.ResolveConnectionString(builder.Configuration));
//#else
// The lists of the application are materialized views in PostgreSQL, whatever the event store is.
var viewConnectionString = ViewDatabase.ResolveConnectionString(builder.Configuration, eventStoreConnectionString);
await PostgresDatabase.EnsureExistsAsync(viewConnectionString);
builder.Configuration[$"ConnectionStrings:{ViewDatabase.ConnectionName}"] = viewConnectionString;
//#endif

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Blob storage for large snapshots
builder.AddKeyedAzureBlobServiceClient("MultiProjectionOffload");
SiloStorage.AddClients(builder);

// The event store, chosen by the AppHost
var databaseType = builder.Configuration["Sekiban:Database"];

builder.UseOrleans(silo =>
{
    // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
    silo.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));
    SiloEndpoints.Configure(silo, builder.Configuration, builder.Environment);
    SiloStorage.Configure(silo, builder.Configuration);
    ConfigureOrleansServices(silo, builder.Environment, databaseType, builder.Configuration);
});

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
    // The library writes camelCase and in bulk. It takes the client from the services.
    builder.AddAzureCosmosClient("SekibanDcbCosmos", configureClientOptions: (_, options) =>
    {
        options.SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase };
        options.AllowBulkExecution = true;
        options.MaxRetryAttemptsOnRateLimitedRequests = 15;
        options.MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(60);
    });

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
else if (databaseType == "postgres")
{
    builder.Services.AddSingleton<IEventStore, PostgresEventStore>();
    builder.Services.AddSekibanDcbPostgresWithAspire();
    builder.Services.AddSingleton<IMultiProjectionStateStore, Sekiban.Dcb.Postgres.PostgresMultiProjectionStateStore>();
}
else
{
    throw new InvalidOperationException(
        $"Sekiban:Database is '{databaseType}'. Use 'cosmos', 'postgres' or 'sqlite'. The AppHost sets it.");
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
//#if (sqlserver)
builder.Services.AddSekibanDcbMaterializedViewSqlServer(
//#else
builder.Services.AddSekibanDcbMaterializedViewPostgres(
//#endif
    builder.Configuration,
    connectionStringName: ViewDatabase.ConnectionName,
    registerHostedWorker: false);
builder.Services.AddSekibanDcbMaterializedViewOrleans();
builder.Services.AddSingleton<ViewReader>();

// The weather sample shows the unsafe window view: it shows an event as soon as it reads it, and the runtime moves the
// event to the safe table later. The view has no notifications, it reads the event store again and again: every second,
// or every 5 seconds with Cosmos DB, which charges for each read. A new forecast can take that long to appear.
//#if (sqlserver)
builder.Services.AddSekibanDcbUnsafeWindowMvSqlServer<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
//#else
builder.Services.AddSekibanDcbUnsafeWindowMv<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
//#endif
    builder.Configuration,
    connectionStringName: ViewDatabase.ConnectionName,
    idleDelay: TimeSpan.FromSeconds(databaseType == "cosmos" ? 5 : 1));

if (TemplateEnvironment.IsDevelopment(builder.Environment.EnvironmentName))
    builder.Services.AddHostedService<SampleUsers>();

builder.Services.AddSingleton<SseTopicHub>();
builder.Services.AddHostedService<OrleansStreamEventRouter>();

builder.Services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddTransient<NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddSingleton<IStreamDestinationResolver>(sp =>
    new DefaultOrleansStreamDestinationResolver(SiloStorage.StreamProvider, "AllEvents", Guid.Empty,
        sp.GetRequiredService<IServiceIdProvider>()));
builder.Services.AddSingleton<IEventSubscriptionResolver>(sp =>
    new DefaultOrleansEventSubscriptionResolver(SiloStorage.StreamProvider, "AllEvents", Guid.Empty));
builder.Services.AddSingleton<IEventPublisher, OrleansEventPublisher>();
builder.Services.AddSingleton<IBlobStorageSnapshotAccessor>(sp =>
{
    var blobServiceClient = sp.GetRequiredKeyedService<BlobServiceClient>("MultiProjectionOffload");
    return new AzureBlobStorageSnapshotAccessor(blobServiceClient, "multiprojection-snapshot-offload");
});
builder.Services.AddTransient<ISekibanExecutor, OrleansDcbExecutor>();
builder.Services.AddScoped<IActorObjectAccessor, OrleansActorObjectAccessor>();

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
startupLogger.LogInformation("Database type: {DatabaseType}", databaseType);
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
            EnableDynamicSafeWindow = databaseType != "sqlite" && !SiloStorage.UsesMemoryStreams(configuration),
            MaxExtraSafeWindowMs = 30000,
            LagEmaAlpha = 0.3,
            LagDecayPerSecond = 0.98,
            // A query during catch-up waits at most 5 s, then gets 503 + Retry-After (below the web front ends' 10 s attempt timeout).
            FirstQueryCatchUpMaxWaitMs = 5000
        };
        services.AddTransient(_ => dynamicOptions);
    });
}
