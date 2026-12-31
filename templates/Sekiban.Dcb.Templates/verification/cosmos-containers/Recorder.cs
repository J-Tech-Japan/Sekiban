using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Azure.Cosmos;

namespace CosmosContainers;

/// <summary>Stands in for Cosmos DB: it has no container yet and accepts every new one.</summary>
internal sealed class Recorder : HttpMessageHandler
{
    private const string Endpoint = "https://cosmos.invalid/";

    public Dictionary<string, JsonNode> Containers { get; } = [];

    public CosmosClient CreateClient() => new(
        Endpoint,
        Convert.ToBase64String(new byte[32]),
        new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () => new HttpClient(this, disposeHandler: false)
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath.Trim('/');
        if (path.Length == 0)
        {
            return Json(HttpStatusCode.OK, $$$"""
                {"id":"none","_rid":"none","writableLocations":[{"name":"none","databaseAccountEndpoint":"{{{Endpoint}}}"}],
                 "readableLocations":[{"name":"none","databaseAccountEndpoint":"{{{Endpoint}}}"}],
                 "userConsistencyPolicy":{"defaultConsistencyLevel":"Session"}}
                """);
        }

        if (request.Method != HttpMethod.Post)
        {
            return Json(HttpStatusCode.NotFound, """{"code":"NotFound","message":"none"}""");
        }

        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        if (path.Split('/') is ["dbs", var database, "colls"])
        {
            var container = JsonNode.Parse(body)!;
            Containers[$"{database}/{container["id"]}"] = container;
        }

        return Json(HttpStatusCode.Created, body);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
