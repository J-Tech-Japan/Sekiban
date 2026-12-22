using SekibanDcbOrleansAws.ApiService.Health;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Orleans.ServiceId;
using SekibanDcbOrleansAws.ApiService;
using Dcb.Domain.WithoutResult;
using Dcb.Domain.WithoutResult.ClassRoom;
using Dcb.Domain.WithoutResult.Enrollment;
using Dcb.Domain.WithoutResult.Queries;
using Dcb.Domain.WithoutResult.Student;
using Dcb.Domain.WithoutResult.Weather;
using DcbOrleans.WithoutResult.ApiService.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Orleans.Storage;
using Scalar.AspNetCore;
using Sekiban.Dcb.Capabilities;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.BlobStorage.S3;
using Sekiban.Dcb.DynamoDB;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Grains;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.ColdEvents;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.Tags;
using DcbOrleans.WithoutResult.ApiService;
using DcbOrleans.WithoutResult.ApiService.Endpoints;
using Dcb.Domain.WithoutResult.MaterializedViews;
using Dapper;

var builder = WebApplication.CreateBuilder(args);
// This identity partitions all event, projection and MV data. Keep it stable once data exists.
// Use a distinct identity for each application sharing storage in a multi-service deployment.
const string defaultServiceId = "sekiban-app";
var serviceId = ServiceIdentity.Resolve(builder.Configuration, defaultServiceId);

// Configure logging to suppress noisy AWS SDK logs in development
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddFilter("Amazon", LogLevel.Error);
    builder.Logging.AddFilter("Amazon.Runtime", LogLevel.Error);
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

var databaseType = builder.Configuration.GetSection("Sekiban").GetValue<string>("Database")?.ToLower() ?? "dynamodb";
var useInMemoryStreams = builder.Configuration.GetValue<bool>("Orleans:UseInMemoryStreams", true);

// Determine if running locally (Aspire/LocalStack) vs in AWS
// Only check DynamoDb:ServiceUrl - this is set when using LocalStack
// The shipped AWS dev stack uses Staging; local AppHost runs use Development.
var isLocalDevelopment = !string.IsNullOrEmpty(builder.Configuration["DynamoDb:ServiceUrl"]);

// In AWS deployment, we use RDS for Orleans (SQS streams not yet available due to SDK version conflict)
// In local development, we use in-memory everything
if (!isLocalDevelopment && !useInMemoryStreams)
{
    // AWS Deployment mode - will use RDS for Orleans clustering/state
    // Note: SQS streaming is not yet available, so we still use in-memory streams
    // This is valid for production deployment
}
else if (isLocalDevelopment && !useInMemoryStreams)
{
    // Local mode but trying to use non-memory streams - not supported
    throw new InvalidOperationException(
        "Orleans:UseInMemoryStreams must be true for local development (LocalStack).");
}

// Build RDS connection string early (needed for schema init and Orleans config)
string? rdsConnectionString = null;
if (!isLocalDevelopment)
{
    var rdsHost = builder.Configuration["RDS_HOST"];
    var rdsPort = builder.Configuration["RDS_PORT"] ?? "5432";
    var rdsUsername = builder.Configuration["RDS_USERNAME"];
    var rdsPassword = builder.Configuration["RDS_PASSWORD"];
    var rdsDatabase = builder.Configuration["RDS_DATABASE"];

    if (!string.IsNullOrEmpty(rdsHost) && !string.IsNullOrEmpty(rdsUsername))
    {
        rdsConnectionString = $"Host={rdsHost};Port={rdsPort};Database={rdsDatabase};Username={rdsUsername};Password={rdsPassword}";
    }
    else
    {
        rdsConnectionString = builder.Configuration["RdsConnectionString"] ??
                              builder.Configuration.GetConnectionString("Orleans");
    }

    // Initialize Orleans schema if RDS is configured (with retries for RDS startup time)
    if (!string.IsNullOrEmpty(rdsConnectionString))
    {
        Console.WriteLine("Initializing Orleans PostgreSQL schema...");
        var schemaInitializer = new OrleansSchemaInitializer(
            LoggerFactory.Create(b => b.AddConsole()).CreateLogger<OrleansSchemaInitializer>());

        // Retry schema initialization to handle RDS startup delays
        var maxRetries = 12;
        var retryDelay = TimeSpan.FromSeconds(10);
        var schemaInitialized = false;
        for (var retry = 0; retry < maxRetries; retry++)
        {
            try
            {
                schemaInitializer.InitializeAsync(rdsConnectionString).GetAwaiter().GetResult();
                Console.WriteLine("Orleans schema initialized successfully.");
                schemaInitialized = true;
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Schema initialization attempt {retry + 1}/{maxRetries} failed: {ex.Message}");
                if (retry < maxRetries - 1)
                {
                    Console.WriteLine($"Retrying in {retryDelay.TotalSeconds}s...");
                    Thread.Sleep(retryDelay);
                }
            }
        }
        if (!schemaInitialized)
        {
            Console.WriteLine("WARNING: Orleans schema initialization failed after all retries. Proceeding anyway - schema may already exist.");
        }
    }
}

// Configure Orleans
builder.UseOrleans(config =>
{
    // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
    config.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));
    if (isLocalDevelopment)
    {
        // Local development: use localhost clustering
        config.UseLocalhostClustering();
    }
    else
    {
        // AWS deployment: use AdoNet clustering with RDS PostgreSQL
        config.UseAdoNetClustering(options =>
        {
            options.ConnectionString = rdsConnectionString;
            options.Invariant = "Npgsql";
        });

        // Only use AdoNet grain storage when NOT using in-memory streams
        // to avoid conflicts with memory grain storage providers
        if (!useInMemoryStreams)
        {
            config.AddAdoNetGrainStorage("OrleansStorage", options =>
            {
                options.ConnectionString = rdsConnectionString;
                options.Invariant = "Npgsql";
            });

            config.AddAdoNetGrainStorage("PubSubStore", options =>
            {
                options.ConnectionString = rdsConnectionString;
                options.Invariant = "Npgsql";
            });
        }

        config.UseAdoNetReminderService(options =>
        {
            options.ConnectionString = rdsConnectionString;
            options.Invariant = "Npgsql";
        });

        // Configure Orleans endpoint for ECS
        var siloPort = builder.Configuration.GetValue<int>("Orleans:SiloPort", 11111);
        var gatewayPort = builder.Configuration.GetValue<int>("Orleans:GatewayPort", 30000);

        config.Configure<Orleans.Configuration.EndpointOptions>(options =>
        {
            options.SiloPort = siloPort;
            options.GatewayPort = gatewayPort;
            // In ECS Fargate, we need to get the private IP
            options.AdvertisedIPAddress = GetPrivateIpAddress();
        });
    }

    // Configure streams
    // Note: SQS streaming is not yet available due to AWS SDK version conflict
    // (Orleans SQS 9.2.1 requires AWS SDK v3, but Sekiban DynamoDB uses AWS SDK v4)
    // For now, use in-memory streams for both local and AWS deployment
    // TODO: Add SQS support when Orleans SQS package supports AWS SDK v4
    config.AddMemoryStreams("EventStreamProvider", configurator =>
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

    config.AddMemoryStreams("DcbOrleansQueue", configurator =>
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

    // Memory grain storage (used for both local and AWS until SQS is available)
    if (isLocalDevelopment || useInMemoryStreams)
    {
        config.AddMemoryGrainStorageAsDefault();
        config.AddMemoryGrainStorage("OrleansStorage");
        config.AddMemoryGrainStorage("dcb-orleans-queue");
        config.AddMemoryGrainStorage("DcbOrleansGrainTable");
        config.AddMemoryGrainStorage("EventStreamProvider");
        config.AddMemoryGrainStorage("PubSubStore");
    }

    // Orleans will automatically discover grains in the same assembly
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
        var dynamicOptions = new GeneralMultiProjectionActorOptions
        {
            SafeWindowMs = 20000,
            EnableDynamicSafeWindow = !useInMemoryStreams,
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

// Register the materialized view runtime. The Postgres + Orleans pieces are wired only when a
// `DcbMaterializedViewPostgres` connection string is supplied — the AWS template runs with
// DynamoDB by default but can opt into a Postgres-backed read model.
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.ServiceId = serviceId;
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromSeconds(1);
});
builder.Services.AddMaterializedView<ClassRoomEnrollmentMvV1>();

if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("DcbMaterializedViewPostgres")))
{
    builder.Services.AddSekibanDcbMaterializedViewPostgres(
        builder.Configuration,
        connectionStringName: "DcbMaterializedViewPostgres",
        registerHostedWorker: false);
    builder.Services.AddSekibanDcbMaterializedViewOrleans();

    // Unsafe Window materialized view (v10.2.0) — safe/unsafe split read model
    // with automatic safe promotion. Shares the `DcbMaterializedViewPostgres`
    // database; the runtime owns DDL, catchup and promotion as a hosted service.
    builder.Services.AddSekibanDcbUnsafeWindowMv<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
        builder.Configuration,
        connectionStringName: "DcbMaterializedViewPostgres");
}

// Map snake_case Postgres columns onto PascalCase row classes used by the materialized view endpoints.
DefaultTypeMap.MatchNamesWithUnderscores = true;

// Configure database storage based on configuration
if (databaseType != "dynamodb")
{
    throw new InvalidOperationException(
        $"Unsupported Sekiban:Database '{databaseType}'. " +
        "This AWS-focused ApiService only supports 'dynamodb'.");
}

builder.Services.AddSekibanDcbDynamoDbWithAspire();
builder.Services.AddSingleton<IMultiProjectionStateStore, DynamoMultiProjectionStateStore>();
builder.Services.AddSekibanDcbS3BlobStorage(builder.Configuration);
// LocalStack starts without the snapshot bucket; create it in local development (never against real AWS).
if (builder.Environment.IsDevelopment() &&
    LocalS3BucketInitializer.IsLocalEndpoint(builder.Configuration["S3BlobStorage:ServiceUrl"]))
{
    builder.Services.AddHostedService<LocalS3BucketInitializer>();
}

builder.Services.AddTransient<IGrainStorageSerializer, NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddTransient<NewtonsoftJsonDcbOrleansSerializer>();
builder.Services.AddSingleton<IStreamDestinationResolver>(sp =>
    new DefaultOrleansStreamDestinationResolver("EventStreamProvider", "AllEvents", Guid.Empty,
        sp.GetRequiredService<IServiceIdProvider>()));
builder.Services.AddSingleton<IEventSubscriptionResolver>(sp =>
    new DefaultOrleansEventSubscriptionResolver("EventStreamProvider", "AllEvents", Guid.Empty));
builder.Services.AddSingleton<IEventPublisher, OrleansEventPublisher>();
// Note: IEventSubscription is now created per-grain via IEventSubscriptionResolver
builder.Services.AddTransient<ISekibanExecutor, OrleansDcbExecutor>();
builder.Services.AddScoped<IActorObjectAccessor, OrleansActorObjectAccessor>();

// Note: TagStatePersistent is not needed when using Orleans as Orleans grains have their own persistence
// IEventStore is already registered via AddSekibanDcbDynamoDbWithAspire

if (builder.Environment.IsDevelopment())
{
    // Add CORS services
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
            // Allow any origin in development for easier testing
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        });
    });
}
// Fail-closed startup guard: in Production, refuses to start on a testing executor (always — no override) or a
// Volatile/Unknown store (Volatile authorisable by name via AllowVolatileStorageInProduction, storage only).
// Development only logs the banner. Must come AFTER the Sekiban registrations. Contract:
// https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm/11_storage_providers.md
builder.Services.AddSekibanDcbProductionGuard();

// Storage registrations may supply the legacy provider: replace them after ALL storage registrations.
ServiceIdentity.Register(builder.Services, serviceId);

var app = builder.Build();

// DynamoDB tables will be created automatically by DynamoDbInitializer

var apiRoute = app.MapGroup("/api")
    .AddEndpointFilter<QueryParameterValidationFilter>();

// Configure the HTTP request pipeline.
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    // Use CORS middleware only in Development (matches AddCors registration)
    app.UseCors();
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
            async ([FromServices] IEventStore eventStore) =>
            {
                var events = (await eventStore.ReadAllEventsAsync()).ToList();
                Console.WriteLine($"[Debug] ReadAllEventsAsync returned {events.Count} events");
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
    .WithName("InputWeatherForecast")
    ;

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
    .WithName("UpdateWeatherForecastLocation")
    ;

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
            async ([FromQuery] string name, [FromServices] IClusterClient client) =>
            {
                var start = DateTime.UtcNow;
                Console.WriteLine($"[PersistEndpoint] Request name={name} start={start:O}");
                var grain = client.GetGrain<IMultiProjectionGrain>(ServiceIdGrainKey.Build(serviceId, name));
                try
                {
                    var saved = await grain.PersistStateAsync();
                    var end = DateTime.UtcNow;
                    Console.WriteLine($"[PersistEndpoint] Success name={name} elapsed={(end - start).TotalMilliseconds:F1}ms");
                    return Results.Ok(new { success = saved, elapsedMs = (end - start).TotalMilliseconds });
                }
                catch (Exception persistFailure)
                {
                    var end = DateTime.UtcNow;
                    var err = persistFailure.Message;
                    Console.WriteLine($"[PersistEndpoint] Failure name={name} elapsed={(end - start).TotalMilliseconds:F1}ms error={err}");
                    return ProjectionErrors.Map(persistFailure, Results.BadRequest(new { error = err, elapsedMs = (end - start).TotalMilliseconds }));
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
    .WithName("RemoveWeatherForecast")
    ;


// Materialized view endpoints depend on the Orleans MV runtime, which is registered only when a
// `DcbMaterializedViewPostgres` connection string is supplied. Skip the route when MV is off so
// requests get a clean 404 rather than a DI resolution failure.
if (app.Services.GetService<IMvOrleansQueryAccessor>() is not null)
{
    apiRoute.MapMaterializedViewEndpoints();

    // Unsafe Window MV sample endpoints — unsafe-first reads via the generated
    // `current` / `current_live` Postgres views plus a diagnostics counter.
    // Registered only when the UWMV runtime was wired above.
    var uwmvResolverKey = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvRegistration
        .SchemaResolverKey<WeatherForecastUnsafeWindowMvV1>();
    var uwmvConnectionKey = Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvRegistration
        .ConnectionStringKey<WeatherForecastUnsafeWindowMvV1>();

    apiRoute
        .MapGet(
            "/weatherforecast-uwmv",
            async (
                [FromServices] IServiceProvider sp,
                [FromQuery] bool? includeDeleted,
                CancellationToken ct) =>
            {
                var resolver = sp.GetRequiredKeyedService<Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvSchemaResolver>(uwmvResolverKey);
                var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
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
                        ORDER BY forecast_date DESC, forecast_id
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
                var resolver = sp.GetRequiredKeyedService<Sekiban.Dcb.MaterializedView.Postgres.UnsafeWindowMvSchemaResolver>(uwmvResolverKey);
                var connectionString = sp.GetRequiredKeyedService<string>(uwmvConnectionKey);

                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
                await connection.OpenAsync(ct);

                var safeCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                    connection,
                    new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable}", cancellationToken: ct));
                var unsafeCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                    connection,
                    new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable}", cancellationToken: ct));
                var needsRebuildCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                    connection,
                    new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.UnsafeTable} WHERE _needs_rebuild = TRUE", cancellationToken: ct));
                var tombstoneCount = await Dapper.SqlMapper.ExecuteScalarAsync<long>(
                    connection,
                    new Dapper.CommandDefinition($"SELECT COUNT(*) FROM {resolver.SafeTable} WHERE _is_deleted = TRUE", cancellationToken: ct));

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
}

app.MapDefaultEndpoints();

app.Run();

// Helper method to get private IP address for ECS Fargate
static System.Net.IPAddress GetPrivateIpAddress()
{
    // In ECS Fargate, the task gets a private IP from the VPC
    // We can use ECS metadata endpoint or enumerate network interfaces
    var ecsMetadataUri = Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4");

    if (!string.IsNullOrEmpty(ecsMetadataUri))
    {
        try
        {
            using var client = new System.Net.Http.HttpClient();
            var response = client.GetStringAsync($"{ecsMetadataUri}/task").Result;
            // Parse the response to get the IP address
            // For simplicity, fall back to DNS-based resolution
        }
        catch
        {
            // Fall through to DNS-based resolution
        }
    }

    // Fall back to getting the first non-loopback IPv4 address
    var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
    foreach (var ip in host.AddressList)
    {
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !System.Net.IPAddress.IsLoopback(ip))
        {
            return ip;
        }
    }

    // Last resort: return loopback
    return System.Net.IPAddress.Loopback;
}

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
