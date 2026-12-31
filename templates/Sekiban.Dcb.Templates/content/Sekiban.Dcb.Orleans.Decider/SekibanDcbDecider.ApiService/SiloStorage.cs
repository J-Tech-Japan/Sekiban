using Azure.Data.Tables;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Orleans.Clustering.Cosmos;
using Orleans.Configuration;

namespace SekibanDcbDecider.ApiService;

/// <summary>
///     Where the silo keeps its grains and reminders, and how it streams events. The AppHost decides this in its
///     section <c>Stack</c> and passes <c>Stack:GrainStorage</c> and <c>Stack:Stream</c>. Orleans itself reads the
///     clustering from the settings of the AppHost.
/// </summary>
internal static class SiloStorage
{
    public const string StreamProvider = "EventStreamProvider";
    private const string PubSubStore = "PubSubStore";
    private const string Cosmos = "SekibanDcbCosmos";
    private const string ClusteringTable = "DcbOrleansClusteringTable";
    private const string GrainState = "DcbOrleansGrainState";
    private const string EventHub = "DcbOrleansEvents";
    private const string StreamCheckpoints = "DcbOrleansStreamCheckpoints";
    private const string StreamQueue = "DcbOrleansStreamQueue";

    public static bool UsesMemoryStreams(IConfiguration configuration) => configuration["Stack:Stream"] == "memory";

    /// <summary>The clients of the chosen services, with their health checks.</summary>
    public static void AddClients(IHostApplicationBuilder builder)
    {
        if (UsesCosmos(builder.Configuration))
        {
            builder.AddKeyedAzureCosmosClient(Cosmos);
        }
        else
        {
            builder.AddKeyedAzureTableServiceClient(ClusteringTable);
            builder.AddKeyedAzureBlobServiceClient(GrainState);
        }

        switch (builder.Configuration["Stack:Stream"])
        {
            case "eventhubs":
                builder.AddKeyedAzureTableServiceClient(StreamCheckpoints);
                break;
            case "queue":
                builder.AddKeyedAzureQueueServiceClient(StreamQueue);
                break;
        }
    }

    public static void Configure(ISiloBuilder silo, IConfiguration configuration)
    {
        var memoryStreams = UsesMemoryStreams(configuration);
        // "Default" is for the grains you add, "OrleansStorage" for those of Sekiban. The subscriptions of a stream in
        // memory end with the silo, so they are not stored.
        string[] stores = memoryStreams ? ["Default", "OrleansStorage"] : ["Default", "OrleansStorage", PubSubStore];
        if (UsesCosmos(configuration))
        {
            UseCosmos(silo, stores, configuration.GetValue<bool>("CosmosDb:CreateContainers"));
        }
        else
        {
            UseAzureStorage(silo, stores);
        }

        // Azure starts new instances for every deployment. Their entries in the membership table must not stay there.
        silo.Configure<ClusterMembershipOptions>(options =>
        {
            options.DefunctSiloExpiration = TimeSpan.FromMinutes(5);
            options.DefunctSiloCleanupPeriod = TimeSpan.FromMinutes(1);
            options.NumMissedTableIAmAliveLimit = 2;
        });

        switch (configuration["Stack:Stream"])
        {
            case "memory":
                AddMemoryStream(silo);
                break;
            case "eventhubs":
                AddEventHubsStream(silo, GetConnection(configuration, EventHub));
                break;
            case "queue":
                AddQueueStream(silo);
                break;
            case var other:
                throw new InvalidOperationException($"Stack:Stream is '{other}'. Use 'memory', 'eventhubs' or 'queue'.");
        }
    }

    private static bool UsesCosmos(IConfiguration configuration) => configuration["Stack:GrainStorage"] switch
    {
        "cosmos" => true,
        "azurestorage" => false,
        var other => throw new InvalidOperationException(
            $"Stack:GrainStorage is '{other}'. Use 'cosmos' or 'azurestorage'. The AppHost sets it.")
    };

    private static void UseCosmos(ISiloBuilder silo, string[] stores, bool createContainers)
    {
        // An identity in Azure cannot create containers. There the deployment creates them.
        silo.Services.Configure<CosmosClusteringOptions>(options => options.IsResourceCreationEnabled = createContainers);
        silo.UseCosmosReminderService(options =>
        {
            options.ConfigureCosmosClient(GetClient);
            options.IsResourceCreationEnabled = createContainers;
        });
        foreach (var store in stores)
        {
            silo.AddCosmosGrainStorage(store, options =>
            {
                options.ConfigureCosmosClient(GetClient);
                options.IsResourceCreationEnabled = createContainers;
            });
        }

        static ValueTask<CosmosClient> GetClient(IServiceProvider services) =>
            new(services.GetRequiredKeyedService<CosmosClient>(Cosmos));
    }

    private static void UseAzureStorage(ISiloBuilder silo, string[] stores)
    {
        silo.UseAzureTableReminderService(options => options.Configure<IServiceProvider>((reminders, services) =>
            reminders.TableServiceClient = services.GetRequiredKeyedService<TableServiceClient>(ClusteringTable)));
        foreach (var store in stores)
        {
            silo.AddAzureBlobGrainStorage(store, options => options.Configure<IServiceProvider>((storage, services) =>
            {
                storage.BlobServiceClient = services.GetRequiredKeyedService<BlobServiceClient>(GrainState);
                storage.ContainerName = "sekiban-grainstate";
            }));
        }
    }

    private static void AddMemoryStream(ISiloBuilder silo)
    {
        silo.AddMemoryGrainStorage(PubSubStore);
        silo.AddMemoryStreams(StreamProvider, stream =>
        {
            stream.ConfigurePartitioning(8);
            stream.ConfigurePullingAgent(options => options.Configure(agent =>
            {
                agent.GetQueueMsgsTimerPeriod = TimeSpan.FromMilliseconds(100);
                agent.BatchContainerBatchSize = 100;
            }));
        });
    }

    private static void AddEventHubsStream(ISiloBuilder silo, string connection) =>
        silo.AddEventHubStreams(StreamProvider, stream =>
        {
            stream.ConfigureEventHub(options => options.Configure(eventHub =>
            {
                var target = EventHubsConnectionStringProperties.Parse(connection);
                if (target.SharedAccessKey is null)
                {
                    // Azure: the managed identity of the application.
                    eventHub.ConfigureEventHubConnection(
                        target.FullyQualifiedNamespace, target.EventHubName, "$Default", new DefaultAzureCredential());
                }
                else
                {
                    // The emulator.
                    eventHub.ConfigureEventHubConnection(connection, target.EventHubName, "$Default");
                }
            }));
            stream.UseAzureTableCheckpointer(options => options.Configure<IServiceProvider>((checkpoints, services) =>
            {
                checkpoints.TableServiceClient = services.GetRequiredKeyedService<TableServiceClient>(StreamCheckpoints);
                checkpoints.TableName = "EventHubCheckpoints";
                checkpoints.PersistInterval = TimeSpan.FromSeconds(10);
            }));
        });

    private static void AddQueueStream(ISiloBuilder silo) =>
        silo.AddAzureQueueStreams(StreamProvider, stream =>
        {
            stream.ConfigureAzureQueue(options => options.Configure<IServiceProvider>((queue, services) =>
            {
                queue.QueueServiceClient = services.GetRequiredKeyedService<QueueServiceClient>(StreamQueue);
                queue.QueueNames =
                [
                    "dcborleans-eventstreamprovider-0", "dcborleans-eventstreamprovider-1", "dcborleans-eventstreamprovider-2"
                ];
                queue.MessageVisibilityTimeout = TimeSpan.FromMinutes(2);
            }));
            stream.Configure<HashRingStreamQueueMapperOptions>(options => options.Configure(mapper => mapper.TotalQueueCount = 3));
            stream.ConfigurePullingAgent(options => options.Configure(agent =>
            {
                agent.GetQueueMsgsTimerPeriod = TimeSpan.FromSeconds(1);
                agent.BatchContainerBatchSize = 256;
                agent.StreamInactivityPeriod = TimeSpan.FromMinutes(10);
            }));
            stream.ConfigureCacheSize(8192);
        });

    private static string GetConnection(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) ??
        throw new InvalidOperationException($"Required setting ConnectionStrings:{name} is missing.");
}
