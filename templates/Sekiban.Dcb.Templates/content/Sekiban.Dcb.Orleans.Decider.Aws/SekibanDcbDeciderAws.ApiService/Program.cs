using SekibanDcbDeciderAws.ApiService.Health;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Orleans.ServiceId;
using Microsoft.Extensions.DependencyInjection;
using Dcb.EventSource;
using Orleans.Configuration;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Storage;
using Scalar.AspNetCore;
using Sekiban.Dcb.Capabilities;
using Sekiban.Dcb;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Orleans;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.DynamoDB;
using Sekiban.Dcb.BlobStorage.S3;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.ColdEvents;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.Snapshots;
using Dcb.EventSource.MaterializedViews;
using Dapper;
using SekibanDcbDeciderAws.ApiService;
using SekibanDcbDeciderAws.ApiService.Endpoints;
using SekibanDcbDeciderAws.ApiService.Exceptions;
using SekibanDcbDeciderAws.ApiService.Realtime;
using SekibanDcbDeciderAws.ApiService.Users;
using SekibanDcbDeciderAws.ApiService.Views;

var builder = WebApplication.CreateBuilder(args);
// This identity partitions all event, projection and MV data. Keep it stable once data exists.
// Use a distinct identity for each application sharing storage in a multi-service deployment.
const string defaultServiceId = "sekiban-app";
var serviceId = ServiceIdentity.Resolve(builder.Configuration, defaultServiceId);

// Configure logging to suppress AWS SDK warnings in development
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddFilter("Amazon", LogLevel.Error);
    builder.Logging.AddFilter("Amazon.Runtime", LogLevel.Error);
}

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();
// Readiness checks: Orleans cluster membership, and the first build of the materialized views
builder.Services.AddHealthChecks()
    .AddCheck<OrleansHealthCheck>("orleans", tags: ["ready"])
    .AddCheck<ViewsHealthCheck>("views", tags: ["ready"]);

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
var isLocalDevelopment = !string.IsNullOrEmpty(builder.Configuration["DynamoDb:ServiceUrl"]);

// Build RDS connection string early (needed for schema init, Orleans config and the materialized views)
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

// The lists of the application are materialized views in PostgreSQL. The events are in DynamoDB.
var viewConnectionString = ViewDatabase.ResolveConnectionString(builder.Configuration, rdsConnectionString);
await PostgresDatabase.EnsureExistsAsync(viewConnectionString);
builder.Configuration[$"ConnectionStrings:{ViewDatabase.ConnectionName}"] = viewConnectionString;

// Configure Orleans
builder.UseOrleans(config =>
{
    // Restoring a large multi-projection snapshot can take longer than the default 30 s activation timeout.
    config.Configure<Orleans.Configuration.GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(5));
    if (isLocalDevelopment)
    {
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
            options.AdvertisedIPAddress = GetPrivateIpAddress();
        });
    }

    // Use in-memory streams for development/testing with enhanced configuration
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
        if (builder.Environment.IsDevelopment())
        {
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics, Sekiban.Dcb.MultiProjections.RecordingMultiProjectionEventStatistics>();
        }
        else
        {
            services.AddTransient<Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics, Sekiban.Dcb.MultiProjections.NoOpMultiProjectionEventStatistics>();
        }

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
        services.AddTransient<GeneralMultiProjectionActorOptions>(_ => dynamicOptions);
    });
});

var domainTypes = DomainType.GetDomainTypes();
builder.Services.AddSingleton(domainTypes);

// Register native runtime abstraction interfaces
builder.Services.AddSekibanDcbNativeRuntime();
builder.Services.AddSekibanDcbColdEventDefaults();

// Configure database storage based on configuration
// This comes before every service that reads events: hosted services start in the order of their registration,
// and the storage creates its tables when it starts.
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

// Map snake_case Postgres columns onto PascalCase row classes used by the materialized view endpoints.
DefaultTypeMap.MatchNamesWithUnderscores = true;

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
builder.Services.AddTransient<ISekibanExecutor, OrleansDcbExecutor>();
builder.Services.AddScoped<IActorObjectAccessor, OrleansActorObjectAccessor>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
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

// Log startup configuration
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
startupLogger.LogInformation("Database type: {DatabaseType}", databaseType);

var apiRoute = app.MapGroup("/api")
    .AddEndpointFilter<QueryParameterValidationFilter>();

// Configure the HTTP request pipeline.
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// Use CORS middleware (only in Development where it's configured)
if (app.Environment.IsDevelopment())
{
    app.UseCors();
}

// Map all endpoints
apiRoute.MapStudentEndpoints();
apiRoute.MapClassRoomEndpoints();
apiRoute.MapEnrollmentEndpoints();
apiRoute.MapWeatherEndpoints();
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapProjectionEndpoints();
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapDebugEndpoints();

// MeetingRoom endpoints
apiRoute.MapRoomEndpoints();
apiRoute.MapReservationEndpoints();
apiRoute.MapApprovalEndpoints();
apiRoute.MapUserDirectoryEndpoints();
apiRoute.MapViewStatusEndpoints();
apiRoute.MapStreamEndpoints();

// Test data endpoints
if (TemplateEnvironment.IsDevelopment(app.Environment.EnvironmentName))
    apiRoute.MapTestDataEndpoints();

apiRoute.MapWeatherUnsafeWindowEndpoints();

app.MapDefaultEndpoints();

app.Run();

// Helper method to get private IP address for ECS Fargate
static System.Net.IPAddress GetPrivateIpAddress()
{
    var ecsMetadataUri = Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4");

    if (!string.IsNullOrEmpty(ecsMetadataUri))
    {
        try
        {
            using var client = new System.Net.Http.HttpClient();
            var response = client.GetStringAsync($"{ecsMetadataUri}/task").Result;
        }
        catch { }
    }

    var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
    foreach (var ip in host.AddressList)
    {
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !System.Net.IPAddress.IsLoopback(ip))
        {
            return ip;
        }
    }

    return System.Net.IPAddress.Loopback;
}
