// Compares the Cosmos DB containers of a deployment with those that Sekiban and Orleans create themselves, or creates
// the containers of a deployment in the emulator.
//
// usage: dotnet run -- check  <SekibanDcbCosmos.json> <events|grains|events,grains>
//        dotnet run -- create <SekibanDcbCosmos.json> <connection string of the emulator>
//   SekibanDcbCosmos.json   `bicep build` of the file with the same name in the output of `aspire publish`
//   events, grains          what the deployment keeps in Cosmos DB
//
// "check" needs no Cosmos DB. It runs the creation code of the libraries against an HTTP handler that records the
// requests. It compares the database, the name, the partition key and the index policy.

using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CosmosContainers;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Sekiban.Dcb.CosmosDb;

if (args is not [("check" or "create") and var command, var file, var last])
{
    Console.Error.WriteLine("usage: check <json> <events|grains|events,grains>  |  create <json> <connection string>");
    return 2;
}

var deployed = ReadDeployment(JsonNode.Parse(File.ReadAllText(file))!);
if (command == "create")
{
    using var client = new CosmosClient(last, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
    foreach (var (path, definition) in deployed)
    {
        Database database = await client.CreateDatabaseIfNotExistsAsync(path.Split('/')[0]);
        await database.CreateContainerIfNotExistsAsync(Newtonsoft.Json.JsonConvert.DeserializeObject<ContainerProperties>(definition.ToJsonString()));
        Console.WriteLine($"created {path}");
    }

    return 0;
}

var recorder = new Recorder();
using (var client = recorder.CreateClient())
{
    if (last.Split(',').Contains("events"))
    {
        await CreateEventContainersAsync(client);
    }

    if (last.Split(',').Contains("grains"))
    {
        await CreateGrainContainersAsync(client);
    }
}

var problems = 0;
foreach (var path in recorder.Containers.Keys.Union(deployed.Keys).Order())
{
    var expected = recorder.Containers.TryGetValue(path, out var library) ? Describe(library) : "no container";
    var actual = deployed.TryGetValue(path, out var bicep) ? Describe(bicep) : "no container";
    Console.WriteLine($"{(expected == actual ? "ok  " : "FAIL")} {path}: {expected}");
    if (expected != actual)
    {
        problems++;
        Console.WriteLine($"     deployment: {actual}");
    }
}

if (recorder.Containers.Count == 0)
{
    Console.WriteLine("FAIL the libraries created no container");
    problems++;
}

return problems == 0 ? 0 : 1;

static async Task CreateEventContainersAsync(CosmosClient client)
{
    var context = new CosmosDbContext(client);
    var containers = new DefaultCosmosContainerResolver(context.Options);
    await context.GetEventsContainerAsync(containers.ResolveEventsContainer("any"));
    await context.GetTagsContainerAsync(containers.ResolveTagsContainer("any"));
    await context.GetMultiProjectionStatesContainerAsync(containers.ResolveStatesContainer("any"));
}

static async Task CreateGrainContainersAsync(CosmosClient client)
{
    ValueTask<CosmosClient> GetClient(IServiceProvider _) => new(client);
    var builder = Host.CreateApplicationBuilder();
    builder.UseOrleans(silo => silo
        .UseCosmosClustering(options =>
        {
            options.IsResourceCreationEnabled = true;
            options.ConfigureCosmosClient(GetClient);
        })
        .UseCosmosReminderService(options =>
        {
            options.IsResourceCreationEnabled = true;
            options.ConfigureCosmosClient(GetClient);
        })
        .AddCosmosGrainStorage("Default", options =>
        {
            options.IsResourceCreationEnabled = true;
            options.ConfigureCosmosClient(GetClient);
        }));
    using var host = builder.Build();
    try
    {
        await host.Services.GetRequiredService<IMembershipTable>().InitializeMembershipTableAsync(tryInitTableVersion: false);
    }
    catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
    {
        // The container is recorded. Orleans goes on to read an item, and the recorder has none.
    }

    await host.Services.GetRequiredService<IReminderTable>().StartAsync();
    var lifecycle = new StartOnly();
    ((ILifecycleParticipant<ISiloLifecycle>)host.Services.GetRequiredKeyedService<IGrainStorage>("Default")).Participate(lifecycle);
    await lifecycle.StartAsync();
}

// The containers of the ARM template, by "database/container".
static Dictionary<string, JsonNode> ReadDeployment(JsonNode template)
{
    var resources = template["resources"]!;
    var all = resources is JsonArray list ? list.Select(item => item!) : resources.AsObject().Select(item => item.Value!);
    return all
        .Where(item => (string)item["type"]! == "Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers")
        .ToDictionary(
            item => Regex.Match((string)item["name"]!, @"'([^']+)', '([^']+)'\)\]$", RegexOptions.None, TimeSpan.FromSeconds(1)).Result("$1/$2"),
            item => item["properties"]!["resource"]!);
}

static string Describe(JsonNode container)
{
    var index = container["indexingPolicy"];
    var composites = (index?["compositeIndexes"]?.AsArray() ?? [])
        .Select(composite => $"[{string.Join(", ", composite!.AsArray().Select(path => $"{path!["path"]} {path["order"]}"))}]");
    // Without a policy Cosmos DB indexes everything.
    var included = index is null ? "/*" : Paths("includedPaths");
    return $"key {string.Join(", ", container["partitionKey"]!["paths"]!.AsArray())}; composite {string.Join(" ", composites.Order())}; " +
        $"included {included}; excluded {Paths("excludedPaths")}";

    string Paths(string name) =>
        string.Join(" ", (index?[name]?.AsArray() ?? []).Select(path => (string)path!["path"]!).Order(StringComparer.Ordinal));
}
