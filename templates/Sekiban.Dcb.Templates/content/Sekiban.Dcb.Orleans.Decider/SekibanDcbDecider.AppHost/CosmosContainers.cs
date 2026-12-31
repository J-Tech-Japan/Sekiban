using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.CosmosDB;

namespace SekibanDcbDecider.AppHost;

/// <summary>
///     The containers of the deployment. A managed identity cannot create any, so they must exist before the
///     application starts. They have the names, partition keys and indexes with which Sekiban and Orleans create them
///     in a local run.
/// </summary>
internal static class CosmosContainers
{
    public static void Define(IResourceBuilder<AzureCosmosDBResource> cosmos, bool events, bool grains)
    {
        var indexes = new Dictionary<string, Action<CosmosDBIndexingPolicy>>();
        if (events)
        {
            var database = cosmos.AddCosmosDatabase("SekibanDcb");
            Add(database, "events", "/pk", index => Compose(index, "/serviceId", "/sortableUniqueId"));
            Add(database, "tags", "/pk", index => Compose(index, "/serviceId", "/tag", "/sortableUniqueId"));
            Add(database, "multiProjectionStates", "/pk");
        }

        if (grains)
        {
            var database = cosmos.AddCosmosDatabase("Orleans");
            Add(database, "OrleansStorage", "/PartitionKey", index => Restrict(index, ["/GrainType/?", "/PartitionKey/?"], ["/*"]));
            Add(database, "OrleansReminders", "/PartitionKey", index => Restrict(index, ["/*"], ["/StartAt/?", "/Period/?"]));
            Add(database, "OrleansCluster", "/ClusterId", index => Restrict(index, ["/*"],
            [
                "/Address/?", "/Port/?", "/Generation/?", "/Hostname/?", "/SiloName/?", "/\"SuspectingSilos\"/[]/?",
                "/\"SuspectingTimes\"/[]/?", "/StartTime/?", "/IAmAliveTime/?"
            ]));
        }

        cosmos.ConfigureInfrastructure(infrastructure =>
        {
            foreach (var container in infrastructure.GetProvisionableResources().OfType<CosmosDBSqlContainer>())
            {
                if (indexes.TryGetValue(container.Name.Value!, out var configure))
                {
                    configure(container.Resource.IndexingPolicy = new CosmosDBIndexingPolicy());
                }
            }
        });

        void Add(
            IResourceBuilder<AzureCosmosDBDatabaseResource> database,
            string name,
            string partitionKey,
            Action<CosmosDBIndexingPolicy>? index = null)
        {
            database.AddContainer(name, partitionKey);
            if (index is not null)
            {
                indexes.Add(name, index);
            }
        }
    }

    private static void Compose(CosmosDBIndexingPolicy index, params string[] paths)
    {
        index.IncludedPaths.Add(new CosmosDBIncludedPath { Path = "/*" });
        var composite = new BicepList<CosmosDBCompositePath>();
        foreach (var path in paths)
        {
            composite.Add(new CosmosDBCompositePath { Path = path, Order = CompositePathSortOrder.Ascending });
        }

        index.CompositeIndexes.Add(composite);
    }

    private static void Restrict(CosmosDBIndexingPolicy index, string[] included, string[] excluded)
    {
        foreach (var path in included)
        {
            index.IncludedPaths.Add(new CosmosDBIncludedPath { Path = path });
        }

        foreach (var path in excluded)
        {
            index.ExcludedPaths.Add(new CosmosDBExcludedPath { Path = path });
        }
    }
}
