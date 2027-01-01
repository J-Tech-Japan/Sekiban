using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

namespace SekibanDcbOrleans.AppHost;

/// <summary>
///     Where the application keeps its events and grains, and how it passes events on: the section <c>Stack</c> of the
///     AppHost settings. The choices apply to local runs and to the deployment. The AppHost reads them once and tells
//#if (sqlserver)
///     the API. The views are always in SQL Server.
//#else
///     the API. The views are always in PostgreSQL.
//#endif
/// </summary>
internal sealed record Stack(
    IResourceBuilder<AzureCosmosDBResource>? Cosmos,
    //#if (sqlserver)
    IResourceBuilder<AzurePostgresFlexibleServerResource>? Postgres,
    //#endif
    IResourceBuilder<AzureEventHubsResource>? EventHubs)
{
    public static Stack AddTo(
        IResourceBuilder<DotnetProjectResource> api,
        //#if (postgres)
        IResourceBuilder<AzurePostgresFlexibleServerResource> postgres,
        //#endif
        IResourceBuilder<AzureStorageResource> storage)
    {
        var builder = api.ApplicationBuilder;
        var eventStore = Choose(builder.Configuration, "EventStore", "cosmos", "postgres");
        var grainStorage = Choose(builder.Configuration, "GrainStorage", "cosmos", "azurestorage");
        var stream = Choose(builder.Configuration, "Stream", "eventhubs", "queue");
        // Local runs keep the stream in the memory of the silo, unless this setting is false.
        if (builder.ExecutionContext.IsRunMode && builder.Configuration.GetValue("Orleans:UseInMemoryStreams", true))
        {
            stream = "memory";
        }

        // A local run can keep its events in a SQLite file of the API.
        var sqlite = builder.ExecutionContext.IsRunMode && builder.Configuration["Sekiban:Database"] == "sqlite";

        var cosmos = eventStore == "cosmos" || grainStorage == "cosmos" ? AddCosmos(api) : null;
        //#if (sqlserver)
        var postgres = eventStore == "postgres" ? AddPostgres(builder) : null;
        if (postgres is not null)
        //#else
        if (eventStore == "postgres")
        //#endif
        {
            var events = postgres.AddDatabase("DcbPostgres");
            api.WithReference(events).WaitFor(events);
        }

        // Clustering and reminders are stored where the grains are. The connection of the clustering reaches the silo
        // through the Orleans integration, the rest is in SiloStorage.cs of the API.
        // Fixed values. Aspire would generate them and keep them on the machine that deploys, so a deployment from
        // another machine would start a second cluster on the same stores and lose the state of the grains.
        var orleans = builder.AddOrleans("default").WithClusterId("sekiban-app").WithServiceId("sekiban-app");
        if (grainStorage == "cosmos")
        {
            orleans.WithClustering(cosmos!);
        }
        else
        {
            orleans.WithClustering(storage.AddTables("DcbOrleansClusteringTable"));
            api.WithReference(storage.AddBlobs("DcbOrleansGrainState"));
        }

        var eventHubs = stream == "eventhubs" ? AddEventHubs(api, storage) : null;
        if (stream == "queue")
        {
            api.WithReference(storage.AddQueues("DcbOrleansStreamQueue"));
        }

        api.WithReference(orleans)
            .WithEnvironment("Sekiban__Database", sqlite ? "sqlite" : eventStore)
            .WithEnvironment("Stack__GrainStorage", grainStorage)
            .WithEnvironment("Stack__Stream", stream);

        if (cosmos is not null && builder.ExecutionContext.IsPublishMode)
        {
            CosmosContainers.Define(cosmos, events: eventStore == "cosmos", grains: grainStorage == "cosmos");
        }

        //#if (sqlserver)
        return new Stack(cosmos, postgres, eventHubs);
        //#else
        return new Stack(cosmos, eventHubs);
        //#endif
    }

    //#if (sqlserver)
    private static IResourceBuilder<AzurePostgresFlexibleServerResource> AddPostgres(IDistributedApplicationBuilder builder) =>
        builder.AddAzurePostgresFlexibleServer("dcbOrleansPostgres")
            // The name cannot be changed after the first deployment, so it is fixed and not generated.
            .WithPasswordAuthentication(userName: builder.AddParameter("dcbOrleansPostgres-username", "sekiban"))
            // Named data volume: the events survive an AppHost restart. The generated password is kept in the
            // AppHost user secrets, so it stays the same across restarts and matches the volume.
            .RunAsContainer(container => container.WithDataVolume().WithDbGate());

    //#endif
    private static IResourceBuilder<AzureCosmosDBResource> AddCosmos(IResourceBuilder<DotnetProjectResource> api)
    {
        var builder = api.ApplicationBuilder;
        var cosmos = builder.AddAzureCosmosDB("SekibanDcbCosmos")
            // Named data volume: events and grains survive an AppHost restart.
            .RunAsEmulator(emulator => emulator.WithDataVolume());
        api.WithReference(cosmos)
            .WaitFor(cosmos)
            // The application creates its databases and containers locally. In Azure the deployment does.
            .WithEnvironment("CosmosDb__CreateContainers", builder.ExecutionContext.IsRunMode ? "true" : "false");
        return cosmos;
    }

    private static IResourceBuilder<AzureEventHubsResource> AddEventHubs(
        IResourceBuilder<DotnetProjectResource> api,
        IResourceBuilder<AzureStorageResource> storage)
    {
        var eventHubs = api.ApplicationBuilder.AddAzureEventHubs("eventhubs").RunAsEmulator();
        var hub = eventHubs.AddHub("DcbOrleansEvents").WithProperties(hub => hub.PartitionCount = 4);
        api.WithReference(hub)
            .WaitFor(eventHubs)
            // How far each partition has been read.
            .WithReference(storage.AddTables("DcbOrleansStreamCheckpoints"));
        return eventHubs;
    }

    private static string Choose(IConfiguration configuration, string name, params string[] allowed)
    {
        var value = configuration[$"Stack:{name}"] ?? allowed[0];
        return allowed.Contains(value)
            ? value
            : throw new InvalidOperationException($"Stack:{name} is '{value}'. Use '{string.Join("' or '", allowed)}'.");
    }
}
