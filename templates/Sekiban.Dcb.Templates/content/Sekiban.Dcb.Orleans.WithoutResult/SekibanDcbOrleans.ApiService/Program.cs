using Sekiban.Dcb.Orleans.ServiceId;
using SekibanDcbOrleans.ApiService;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Dcb.Domain.WithoutResult;
using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult.Enrollment;
using Dcb.Domain.WithoutResult.Queries;
using Dcb.Domain.WithoutResult.Student;
using Dcb.Domain.WithoutResult.Weather;
using DcbOrleans.WithoutResult.ApiService.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Orleans.Storage;
using Scalar.AspNetCore;
using Sekiban.Dcb.Capabilities;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.CosmosDb;
using Sekiban.Dcb.Postgres;
using Sekiban.Dcb.Sqlite;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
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
using SekibanDcbOrleans.ApiService.Endpoints;
using SekibanDcbOrleans.ApiService.Health;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dapper;
//#if (sqlserver)
using UnsafeWindowRegistration = Sekiban.Dcb.MaterializedView.SqlServer.UnsafeWindowMvSqlServerRegistration;
using UnsafeWindowSchemaResolver = Sekiban.Dcb.MaterializedView.SqlServer.UnsafeWindowMvSqlServerSchemaResolver;
//#else
using UnsafeWindowRegistration = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvRegistration;
using UnsafeWindowSchemaResolver = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvSchemaResolver;
//#endif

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
builder.Services.AddHealthChecks()
    .AddCheck<OrleansHealthCheck>("orleans", tags: ["ready"]);

// Add services to the container.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<RetryableProjectionExceptionHandler>();

// Add global exception handler
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();


// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Blob storage for large snapshots
builder.AddKeyedAzureBlobServiceClient("MultiProjectionOffload");
SiloStorage.AddClients(builder);

// The event store, chosen by the AppHost
var databaseType = builder.Configuration["Sekiban:Database"];

builder.UseOrleans(config =>
{
    // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
    config.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));
    SiloEndpoints.Configure(config, builder.Configuration, builder.Environment);
    SiloStorage.Configure(config, builder.Configuration);

    config.ConfigureServices(services =>
    {
        services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();
        // Event delivery statistics: enable detailed recording only in Development
        if (builder.Environment.IsDevelopment())
        {
            // Per-grain (per-activation) instance for stats to keep instances isolated
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics, Sekiban.Dcb.MultiProjections.RecordingMultiProjectionEventStatistics>();
        }
        else
        {
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics, Sekiban.Dcb.MultiProjections.NoOpMultiProjectionEventStatistics>();
        }

        // GeneralMultiProjectionActor options: enable dynamic safe window when not using in-memory streams
        // SQLite uses 5s safe window, others use 20s baseline. Dynamic adds observed stream lag up to 30s.
        var dynamicOptions = new GeneralMultiProjectionActorOptions
        {
            SafeWindowMs = databaseType == "sqlite" ? 5000 : 20000,
            EnableDynamicSafeWindow = databaseType != "sqlite" && !SiloStorage.UsesMemoryStreams(builder.Configuration),
            MaxExtraSafeWindowMs = 30000,
            LagEmaAlpha = 0.3,
            LagDecayPerSecond = 0.98,
            // A query during catch-up waits at most 5 s, then gets 503 + Retry-After (below the web front ends' 10 s attempt timeout).
            FirstQueryCatchUpMaxWaitMs = 5000
        };
        // Per-activation scope is appropriate; Orleans constructs grains per activation
        services.AddTransient<GeneralMultiProjectionActorOptions>(_ => dynamicOptions);
    });

    // Orleans will automatically discover and use the EventSurrogate
});

var domainTypes = DomainType.GetDomainTypes();
builder.Services.AddSingleton(domainTypes);

// Register native runtime abstraction interfaces
builder.Services.AddSekibanDcbNativeRuntime();
builder.Services.AddSekibanDcbColdEventDefaults();

// Register the materialized view runtime. Its database follows below.
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.ServiceId = serviceId;
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromMilliseconds(200);
    // An event enters a view when it is older than this window. A larger window tolerates slower commits,
    // but a list that waits for the result of a command answers later.
    options.SafeWindowMs = builder.Configuration.GetValue("MaterializedView:SafeWindowMs", 1000);
});
builder.Services.AddMaterializedView<ClassRoomEnrollmentMvV1>();

// Map snake_case columns onto PascalCase row classes used by the materialized view endpoints.
DefaultTypeMap.MatchNamesWithUnderscores = true;

// Configure database storage based on configuration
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
    // SQLite settings - use local events.db file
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

//#if (sqlserver)
// The materialized views are in SQL Server, whatever the event store is.
var viewConnectionString = builder.Configuration.GetConnectionString("DcbMaterializedViewSqlServer");
if (string.IsNullOrWhiteSpace(viewConnectionString))
{
    throw new InvalidOperationException(
        "The materialized views are in SQL Server. Set the connection string 'DcbMaterializedViewSqlServer'.");
}

SqlMapper.AddTypeHandler(new SqlServerDate());
await SqlServerDatabase.EnsureExistsAsync(viewConnectionString);
builder.Services.AddSekibanDcbMaterializedViewSqlServer(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewSqlServer",
    registerHostedWorker: false);
//#else
// The materialized views are in PostgreSQL, whatever the event store is. Without this connection string the
// application does not start.
builder.Services.AddSekibanDcbMaterializedViewPostgres(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewPostgres",
    registerHostedWorker: false);
//#endif
builder.Services.AddSekibanDcbMaterializedViewOrleans();

// The weather sample shows the unsafe window view: it shows an event as soon as it reads it, and the runtime moves the
// event to the safe table later. The view has no notifications, it reads the event store again and again: every second,
// or every 5 seconds with Cosmos DB, which charges for each read. A new forecast can take that long to appear.
//#if (sqlserver)
builder.Services.AddSekibanDcbUnsafeWindowMvSqlServer<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewSqlServer",
//#else
builder.Services.AddSekibanDcbUnsafeWindowMv<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewPostgres",
//#endif
    idleDelay: TimeSpan.FromSeconds(databaseType == "cosmos" ? 5 : 1));
builder.Services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddTransient<NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddSingleton<IStreamDestinationResolver>(sp =>
    new DefaultOrleansStreamDestinationResolver(SiloStorage.StreamProvider, "AllEvents", Guid.Empty,
        sp.GetRequiredService<IServiceIdProvider>()));
builder.Services.AddSingleton<IEventSubscriptionResolver>(sp =>
    new DefaultOrleansEventSubscriptionResolver(SiloStorage.StreamProvider, "AllEvents", Guid.Empty));
builder.Services.AddSingleton<IEventPublisher, OrleansEventPublisher>();
// Snapshot offload: Azure Blob Storage accessor using dedicated Aspire-configured BlobServiceClient
builder.Services.AddSingleton<IBlobStorageSnapshotAccessor>(sp =>
{
    var blobServiceClient = sp.GetRequiredKeyedService<BlobServiceClient>("MultiProjectionOffload");
    var containerName = "multiprojection-snapshot-offload";
    return new AzureBlobStorageSnapshotAccessor(blobServiceClient, containerName);
});
// Note: IEventSubscription is now created per-grain via IEventSubscriptionResolver
builder.Services.AddTransient<ISekibanExecutor, OrleansDcbExecutor>();
builder.Services.AddScoped<IActorObjectAccessor, OrleansActorObjectAccessor>();

// Note: TagStatePersistent is not needed when using Orleans as Orleans grains have their own persistence
// IEventStoreとDbContextFactoryは既にAddSekibanDcbPostgresWithAspireで登録済み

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

// Database tables will be created automatically by the DatabaseInitializerService
// configured in AddSekibanDcbPostgresWithAspire, so no need to run migrations

var apiRoute = app.MapGroup("/api")
    .AddEndpointFilter<QueryParameterValidationFilter>();

// Configure the HTTP request pipeline.
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// Student endpoints
apiRoute
    .MapPost(
        "/students",
        async ([FromBody] CreateStudent command, [FromServices] ISekibanExecutor executor) =>
        {
            var execution = await executor.ExecuteAsync(command);
            return Results.Ok(
                new
                {
                    studentId = command.StudentId,
                    eventId = execution.EventId,
                    sortableUniqueId = execution.SortableUniqueId,
                    message = "Student created successfully"
                });
        })
        .WithName("CreateStudent");

apiRoute
    .MapGet(
        "/students",
        async (
            [FromServices] ISekibanExecutor executor,
            [FromQuery] int? pageNumber,
            [FromQuery] int? pageSize,
            [FromQuery] string? waitForSortableUniqueId) =>
        {
            var query = new GetStudentListQuery
            {
                PageNumber = pageNumber ?? 1,
                PageSize = pageSize ?? 20,
                WaitForSortableUniqueId = waitForSortableUniqueId
            };
            var result = await executor.QueryAsync(query);
            return Results.Ok(result.Items);
        })
        .WithName("GetStudentList");

apiRoute
    .MapGet(
        "/students/{studentId:guid}",
        async (Guid studentId, [FromServices] ISekibanExecutor executor) =>
        {
            var tag = new StudentTag(studentId);
            var state = await executor.GetTagStateAsync(new TagStateId(tag, nameof(StudentProjector)));
            // A tag that was never written comes back as EmptyTagStatePayload: treat it as not found.
            if (state.Payload is EmptyTagStatePayload)
            {
                throw new NotFoundException("Student", studentId);
            }

            return Results.Ok(
                new
                {
                    studentId,
                    payload = state.Payload as dynamic,
                    version = state.Version
                });
        })
        .WithName("GetStudent");

// ClassRoom endpoints
apiRoute
    .MapPost(
        "/classrooms",
        async ([FromBody] CreateClassRoom command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command, CreateClassRoomHandler.HandleAsync);
            return Results.Ok(
                new
                {
                    classRoomId = command.ClassRoomId,
                    eventId = result.EventId,
                    sortableUniqueId = result.SortableUniqueId,
                    message = "ClassRoom created successfully"
                });
        })
        .WithName("CreateClassRoom");

apiRoute
    .MapGet(
        "/classrooms",
        async (
            [FromServices] ISekibanExecutor executor,
            [FromQuery] int? pageNumber,
            [FromQuery] int? pageSize,
            [FromQuery] string? waitForSortableUniqueId) =>
        {
            var query = new GetClassRoomListQuery
            {
                PageNumber = pageNumber ?? 1,
                PageSize = pageSize ?? 20,
                WaitForSortableUniqueId = waitForSortableUniqueId
            };
            var result = await executor.QueryAsync(query);
            return Results.Ok(result.Items);
        })
        .WithName("GetClassRoomList");

apiRoute
    .MapGet(
        "/classrooms/{classRoomId:guid}",
        async (Guid classRoomId, [FromServices] ISekibanExecutor executor) =>
        {
            var tag = new ClassRoomTag(classRoomId);
            var state = await executor.GetTagStateAsync(new TagStateId(tag, nameof(ClassRoomProjector)));
            // A tag that was never written comes back as EmptyTagStatePayload: treat it as not found.
            if (state.Payload is EmptyTagStatePayload)
            {
                throw new NotFoundException("ClassRoom", classRoomId);
            }

            return Results.Ok(
                new
                {
                    classRoomId,
                    payload = state.Payload as dynamic,
                    version = state.Version
                });
        })
        .WithName("GetClassRoom");

// Enrollment endpoints
apiRoute
    .MapPost(
        "/enrollments/add",
        async ([FromBody] EnrollStudentInClassRoom command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command, EnrollStudentInClassRoomHandler.HandleAsync);
            return Results.Ok(
                new
                {
                    studentId = command.StudentId,
                    classRoomId = command.ClassRoomId,
                    eventId = result.EventId,
                    sortableUniqueId = result.SortableUniqueId,
                    message = "Student enrolled successfully"
                });
        })
        .WithName("EnrollStudent");

apiRoute
    .MapPost(
        "/enrollments/drop",
        async ([FromBody] DropStudentFromClassRoom command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command, DropStudentFromClassRoomHandler.HandleAsync);
            return Results.Ok(
                new
                {
                    studentId = command.StudentId,
                    classRoomId = command.ClassRoomId,
                    eventId = result.EventId,
                    sortableUniqueId = result.SortableUniqueId,
                    message = "Student dropped successfully"
                });
        })
        .WithName("DropStudent");

// Debug endpoint to check database
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapGet(
            "/debug/events",
            async ([FromServices] IEventStore eventStore, [FromServices] ILogger<Program> logger) =>
            {
                var events = (await eventStore.ReadAllEventsAsync()).ToList();
                logger.LogDebug("ReadAllEventsAsync returned {EventCount} events", events.Count);
                return Results.Ok(
                    new
                    {
                        totalEvents = events.Count,
                        events = events.Select(e => new
                        {
                            id = e.Id,
                            type = e.EventType,
                            sortableId = e.SortableUniqueIdValue,
                            tags = e.Tags
                        })
                    });
            })
            .WithName("DebugGetEvents");
}

// Weather endpoints
apiRoute
    .MapGet(
        "/weatherforecast",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromQuery] int? pageNumber,
            [FromQuery] int? pageSize,
            [FromServices] ISekibanExecutor executor) =>
        {
            pageNumber ??= 1;
            pageSize ??= 100;
            var query = new GetWeatherForecastListQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId,
                PageNumber = pageNumber,
                PageSize = pageSize
            };
            var result = await executor.QueryAsync(query);
            return Results.Ok(result.Items);
        })
        .WithName("GetWeatherForecast");

// Weather endpoints (GenericTagMultiProjector)
apiRoute
    .MapGet(
        "/weatherforecastgeneric",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromQuery] int? pageNumber,
            [FromQuery] int? pageSize,
            [FromServices] ISekibanExecutor executor) =>
        {
            pageNumber ??= 1;
            pageSize ??= 100;
            var query = new GetWeatherForecastListGenericQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId,
                PageNumber = pageNumber,
                PageSize = pageSize
            };
            var result = await executor.QueryAsync(query);
            return Results.Ok(result.Items);
        })
        .WithName("GetWeatherForecastGeneric");

// Weather endpoints (Single projector with SafeUnsafeProjectionState)
apiRoute
    .MapGet(
        "/weatherforecastsingle",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromQuery] int? pageNumber,
            [FromQuery] int? pageSize,
            [FromServices] ISekibanExecutor executor) =>
        {
            pageNumber ??= 1;
            pageSize ??= 100;
            var query = new GetWeatherForecastListSingleQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId,
                PageNumber = pageNumber,
                PageSize = pageSize
            };
            var result = await executor.QueryAsync(query);
            return Results.Ok(result.Items);
        })
        .WithName("GetWeatherForecastSingle");

apiRoute
    .MapPost(
        "/inputweatherforecast",
        async ([FromBody] CreateWeatherForecast command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command);
            var createdEvent = result.Events.FirstOrDefault(m => m.Payload is WeatherForecastCreated)?.Payload.As<WeatherForecastCreated>();
            return Results.Ok(
                new
                {
                    success = true,
                    eventId = result.EventId,
                    aggregateId = createdEvent?.ForecastId ?? command.ForecastId,
                    sortableUniqueId = result.SortableUniqueId
                });
        })
    .WithName("InputWeatherForecast");

apiRoute
    .MapPost(
        "/updateweatherforecastlocation",
        async ([FromBody] ChangeLocationName command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command);
            // Renaming to the current name is a successful no-op: no event is written, so there is
            // no event id or sortable id to wait for. `changed` tells the caller which case it got.
            var changed = result.Events.Any();
            return Results.Ok(
                new
                {
                    success = true,
                    changed,
                    eventId = changed ? result.EventId : (Guid?)null,
                    aggregateId = command.ForecastId,
                    sortableUniqueId = result.SortableUniqueId,
                    message = changed ? "Location updated" : "Location unchanged; no event was written"
                });
        })
    .WithName("UpdateWeatherForecastLocation");

// Weather Count endpoint
apiRoute
    .MapGet(
        "/weatherforecast/count",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromServices] ISekibanExecutor executor) =>
        {
            var query = new GetWeatherForecastCountQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId
            };
            var countResult = await executor.QueryAsync(query);
            return Results.Ok(new
            {
                safeVersion = countResult.SafeVersion,
                unsafeVersion = countResult.UnsafeVersion,
                totalCount = countResult.TotalCount
            });
        })
        .WithName("GetWeatherForecastCount");

// Weather Count endpoint for Generic projector
apiRoute
    .MapGet(
        "/weatherforecastgeneric/count",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromServices] ISekibanExecutor executor) =>
        {
            var query = new GetWeatherForecastCountGenericQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId
            };
            var countResult = await executor.QueryAsync(query);
            return Results.Ok(new
            {
                safeVersion = countResult.SafeVersion,
                unsafeVersion = countResult.UnsafeVersion,
                totalCount = countResult.TotalCount,
                isGeneric = true
            });
        })
        .WithName("GetWeatherForecastCountGeneric");

// Weather Count endpoint for Single projector
apiRoute
    .MapGet(
        "/weatherforecastsingle/count",
        async (
            [FromQuery] string? waitForSortableUniqueId,
            [FromServices] ISekibanExecutor executor) =>
        {
            var query = new GetWeatherForecastCountSingleQuery
            {
                WaitForSortableUniqueId = waitForSortableUniqueId
            };
            var countResult = await executor.QueryAsync(query);
            return Results.Ok(new
            {
                safeVersion = countResult.SafeVersion,
                unsafeVersion = countResult.UnsafeVersion,
                totalCount = countResult.TotalCount,
                isSingle = true
            });
        })
        .WithName("GetWeatherForecastCountSingle");

// Event delivery statistics endpoint
apiRoute
    .MapGet(
        "/weatherforecast/event-statistics",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "WeatherForecastProjection"));
            var stats = await grain.GetEventDeliveryStatisticsAsync();
            return Results.Ok(stats);
        })
        .WithName("GetEventDeliveryStatistics");

// Event delivery statistics endpoint for Generic projector
apiRoute
    .MapGet(
        "/weatherforecastgeneric/event-statistics",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "GenericTagMultiProjector_WeatherForecastProjector_WeatherForecast"));
            var stats = await grain.GetEventDeliveryStatisticsAsync();
            return Results.Ok(stats);
        })
        .WithName("GetEventDeliveryStatisticsGeneric");

// Event delivery statistics endpoint for Single projector
apiRoute
    .MapGet(
        "/weatherforecastsingle/event-statistics",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "WeatherForecastProjectorWithTagStateProjector"));
            var stats = await grain.GetEventDeliveryStatisticsAsync();
            return Results.Ok(stats);
        })
        .WithName("GetEventDeliveryStatisticsSingle");

// Projection status endpoints (do not execute projections)
apiRoute
    .MapGet(
        "/weatherforecast/status",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "WeatherForecastProjection"));
            var status = await grain.GetStatusAsync();
            return Results.Ok(status);
        })
        .WithName("GetWeatherForecastStatus");

apiRoute
    .MapGet(
        "/weatherforecastgeneric/status",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "GenericTagMultiProjector_WeatherForecastProjector_WeatherForecast"));
            var status = await grain.GetStatusAsync();
            return Results.Ok(status);
        })
        .WithName("GetWeatherForecastGenericStatus");

apiRoute
    .MapGet(
        "/weatherforecastsingle/status",
        async ([FromServices] IClusterClient client) =>
        {
            var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, "WeatherForecastProjectorWithTagStateProjector"));
            var status = await grain.GetStatusAsync();
            return Results.Ok(status);
        })
        .WithName("GetWeatherForecastSingleStatus");

// Generic projection control endpoints (for persistence + restore testing)
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapGet(
            "/projections/status",
            async ([FromQuery] string name, [FromServices] IClusterClient client) =>
            {
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                return Results.Ok(await grain.GetStatusAsync());
            })
        .WithName("GetProjectionStatus")
        .AddEndpointFilter<KnownProjectorFilter>();

    apiRoute
        .MapPost(
            "/projections/rebuild",
            async ([FromQuery] string name, [FromServices] IClusterClient client) =>
            {
                var start = DateTime.UtcNow;
                try
                {
                    var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                    await grain.RebuildFromEventsAsync();
                    return Results.Ok(new { success = true, elapsedMs = (DateTime.UtcNow - start).TotalMilliseconds });
                }
                catch (Exception ex)
                {
                    return ProjectionErrors.Map(ex, Results.BadRequest(new { error = ex.Message, elapsedMs = (DateTime.UtcNow - start).TotalMilliseconds }));
                }
            })
        .WithName("RebuildProjection")
        .AddEndpointFilter<KnownProjectorFilter>();

    apiRoute
        .MapPost(
            "/projections/persist",
            async ([FromQuery] string name, [FromServices] IClusterClient client, [FromServices] ILogger<Program> logger) =>
            {
                var start = DateTime.UtcNow;
                logger.LogDebug("PersistProjectionState request: name={Name}, start={Start:O}", name, start);
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                try
                {
                    var saved = await grain.PersistStateAsync();
                    var end = DateTime.UtcNow;
                    var elapsedMs = (end - start).TotalMilliseconds;
                    logger.LogDebug("PersistProjectionState success: name={Name}, elapsed={ElapsedMs:F1}ms", name, elapsedMs);
                    return Results.Ok(new { success = saved, elapsedMs });
                }
                catch (Exception persistFailure)
                {
                    var end = DateTime.UtcNow;
                    var elapsedMs = (end - start).TotalMilliseconds;
                    var err = persistFailure.Message;
                    logger.LogWarning("PersistProjectionState failure: name={Name}, elapsed={ElapsedMs:F1}ms, error={Error}", name, elapsedMs, err);
                    return ProjectionErrors.Map(persistFailure, Results.BadRequest(new { error = err, elapsedMs }));
                }
            })
            .WithName("PersistProjectionState")
            .AddEndpointFilter<KnownProjectorFilter>();
}

if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapPost(
            "/projections/deactivate",
            async ([FromQuery] string name, [FromServices] IClusterClient client) =>
            {
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                await grain.RequestDeactivationAsync();
                return Results.Ok(new { success = true });
            })
            .WithName("DeactivateProjection")
            .AddEndpointFilter<KnownProjectorFilter>();
}

if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapPost(
            "/projections/refresh",
            async ([FromQuery] string name, [FromServices] IClusterClient client) =>
            {
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                await grain.RefreshAsync();
                return Results.Ok(new { success = true });
            })
            .WithName("RefreshProjection")
            .AddEndpointFilter<KnownProjectorFilter>();
}

if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapGet(
            "/projections/snapshot",
            async ([FromQuery] string name, [FromQuery] bool? unsafeState, [FromServices] IClusterClient client) =>
            {
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                string snapshotJson;
                try
                {
                    snapshotJson = await grain.GetSnapshotJsonAsync(canGetUnsafeState: unsafeState ?? true);
                }
                catch (Exception snapshotFailure)
                {
                    return ProjectionErrors.Map(snapshotFailure, Results.BadRequest(new { error = snapshotFailure.Message }));
                }
                return Results.Text(snapshotJson, "application/json");
            })
            .WithName("GetProjectionSnapshot")
            .AddEndpointFilter<KnownProjectorFilter>();
}

if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
{
    apiRoute
        .MapPost(
            "/projections/overwrite-version",
            async ([FromQuery] string name, [FromQuery] string newVersion, [FromServices] IClusterClient client) =>
            {
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                var ok = await grain.OverwritePersistedStateVersionAsync(newVersion);
                return ok ? Results.Ok(new { success = true }) : Results.BadRequest(new { error = "No persisted state to overwrite or invalid envelope" });
            })
            .WithName("OverwriteProjectionPersistedVersion")
            .AddEndpointFilter<KnownProjectorFilter>();
}

apiRoute
    .MapPost(
        "/removeweatherforecast",
        async ([FromBody] DeleteWeatherForecast command, [FromServices] ISekibanExecutor executor) =>
        {
            var result = await executor.ExecuteAsync(command);
            return Results.Ok(
                new
                {
                    success = true,
                    eventId = result.EventId,
                    aggregateId = command.ForecastId,
                    sortableUniqueId = result.SortableUniqueId
                });
        })
    .WithName("RemoveWeatherForecast");


apiRoute.MapMaterializedViewEndpoints();

// The sample of the unsafe window view: reads through the generated views `current` and `current_live`, and counters
// for diagnostics.
var uwmvResolverKey = UnsafeWindowRegistration.SchemaResolverKey<WeatherForecastUnsafeWindowMvV1>();
var uwmvConnectionKey = UnsafeWindowRegistration.ConnectionStringKey<WeatherForecastUnsafeWindowMvV1>();

apiRoute
    .MapGet(
        "/weatherforecast-uwmv",
        async (
            [FromServices] IServiceProvider sp,
            [FromQuery] bool? includeDeleted,
            CancellationToken ct) =>
        {
            var resolver = sp.GetRequiredKeyedService<UnsafeWindowSchemaResolver>(uwmvResolverKey);
            var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

            //#if (sqlserver)
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            //#else
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            //#endif
            await connection.OpenAsync(ct);

            var view = (includeDeleted ?? false) ? resolver.CurrentView : resolver.CurrentLiveView;
            // Select only business columns (plus opt-in metadata) so the response shape is
            // stable even if the framework adds or renames internal UWMV metadata columns.
            var rows = await Dapper.SqlMapper.QueryAsync<WeatherForecastUnsafeMvReadModel>(
                connection,
                new Dapper.CommandDefinition(
                    $"""
                    SELECT forecast_id, location, forecast_date, temperature_c, summary,
                           _is_deleted, _last_event_version, _last_sortable_unique_id
                    FROM {view}
                    //#if (sqlserver)
                    ORDER BY forecast_date DESC, CONVERT(CHAR(36), forecast_id)
                    //#else
                    ORDER BY forecast_date DESC, forecast_id
                    //#endif
                    """,
                    cancellationToken: ct));
            return Results.Ok(rows);
        })
    .WithName("GetWeatherForecastUnsafeWindowMv");

apiRoute
    .MapGet(
        "/weatherforecast-uwmv/diagnostics",
        async (
            [FromServices] IServiceProvider sp,
            CancellationToken ct) =>
        {
            var resolver = sp.GetRequiredKeyedService<UnsafeWindowSchemaResolver>(uwmvResolverKey);
            var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

            //#if (sqlserver)
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            //#else
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            //#endif
            await connection.OpenAsync(ct);

            var safeCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                connection,
                new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable}", cancellationToken: ct));
            var unsafeCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                connection,
                new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable}", cancellationToken: ct));
            var needsRebuildCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                connection,
                new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable} WHERE _needs_rebuild = @Yes", new { Yes = true }, cancellationToken: ct));
            var tombstoneCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                connection,
                new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable} WHERE _is_deleted = @Yes", new { Yes = true }, cancellationToken: ct));

            return Results.Ok(new
            {
                safeTable = resolver.SafeTable,
                unsafeTable = resolver.UnsafeTable,
                currentView = resolver.CurrentView,
                currentLiveView = resolver.CurrentLiveView,
                safeCount,
                unsafeCount,
                needsRebuildCount,
                tombstoneCount
            });
        })
    .WithName("GetWeatherForecastUnsafeWindowMvDiagnostics");

app.MapDefaultEndpoints();

app.Run();

// Response shape for /api/weatherforecast-uwmv. Declared as a file-scoped record so the
// endpoint can avoid `SELECT *` (which would couple the API to framework-managed metadata
// columns in the underlying UWMV view).
public sealed record WeatherForecastUnsafeMvReadModel(
    Guid ForecastId,
    string Location,
    DateOnly ForecastDate,
    int TemperatureC,
    string? Summary,
    bool IsDeleted,
    long LastEventVersion,
    string LastSortableUniqueId);
