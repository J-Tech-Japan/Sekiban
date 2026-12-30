using Dcb.EventSource;
using Dcb.EventSource.MeetingRoom.User;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Testing;
using SekibanDcbDeciderAws.ApiService.Endpoints;
using SekibanDcbDeciderAws.ApiService.Exceptions;
using SekibanDcbDeciderAws.ApiService.Users;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>Sends HTTP requests to the real endpoints. The events are kept in memory.</summary>
public class ActingUserTests
{
    private const string AnyId = "11111111-1111-1111-1111-111111111111";
    private static readonly string Start = $"{DateTime.UtcNow.AddHours(1):O}";
    private static readonly string End = $"{DateTime.UtcNow.AddHours(2):O}";

    private static readonly (string Method, string Path, object? Body)[] ForAdministrators =
    [
        ("POST", "/api/rooms", new { roomId = AnyId, name = "Room", capacity = 4, location = "1F" }),
        ("PUT", $"/api/rooms/{AnyId}", new { name = "Room", capacity = 4, location = "1F" }),
        ("POST", $"/api/reservations/{AnyId}/confirm", new { roomId = AnyId }),
        ("POST", $"/api/reservations/{AnyId}/reject", new { roomId = AnyId, approvalRequestId = AnyId, reason = "No" }),
        ("POST", $"/api/approvals/{AnyId}/decision", new { decision = "Approved" }),
        ("POST", $"/api/users/{AnyId}/monthly-limit", new { monthlyReservationLimit = 3 }),
        ("POST", "/api/test-data/generate", null),
        ("POST", "/api/test-data/generate-rooms", null),
        ("POST", "/api/test-data/generate-reservations", null)
    ];

    private static readonly (string Method, string Path, object? Body)[] ForAnyUser =
    [
        ("POST", "/api/reservations/draft", new { roomId = AnyId, startTime = Start, endTime = End, purpose = "Sync" }),
        ("POST", "/api/reservations/quick", new { roomId = AnyId, startTime = Start, endTime = End, purpose = "Sync" }),
        ("POST", $"/api/reservations/{AnyId}/hold", new { roomId = AnyId, requiresApproval = false }),
        ("POST", $"/api/reservations/{AnyId}/cancel", new { roomId = AnyId, reason = "No" }),
        ("POST", $"/api/reservations/{AnyId}/reschedule", new { startTime = Start, endTime = End })
    ];

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private ISekibanExecutor _executor = null!;

    [SetUp]
    public async Task StartAsync()
    {
        var domain = DomainType.GetDomainTypes();
        _executor = new InMemoryDcbExecutorForTesting(domain, new InMemoryEventStore(domain.EventTypes));
        // No sample users: the application is as empty as a new one in production
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_executor);
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
        _app = builder.Build();
        _app.UseExceptionHandler();
        var api = _app.MapGroup("/api");
        api.MapRoomEndpoints();
        api.MapReservationEndpoints();
        api.MapApprovalEndpoints();
        api.MapUserDirectoryEndpoints();
        api.MapTestDataEndpoints();
        await _app.StartAsync();
        _client = new HttpClient
        {
            BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First())
        };
    }

    [TearDown]
    public async Task StopAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Test]
    public async Task EveryCommandForUsers_WithoutAValidActingUser_Is400()
    {
        var deactivated = await RegisterAsync(isAdmin: true);
        await _executor.ExecuteAsync(new DeactivateUser { UserId = deactivated });
        foreach (var request in ForAdministrators.Concat(ForAnyUser))
        {
            foreach (var actingUser in new[] { null, "not-an-id", Guid.CreateVersion7().ToString(), deactivated.ToString() })
            {
                Assert.That((await SendAsync(request, actingUser)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                    $"{request.Method} {request.Path} as {actingUser ?? "nobody"}");
            }
        }
    }

    [Test]
    public async Task EveryCommandForAdministrators_AsAnotherUser_Is403()
    {
        var user = await RegisterAsync(isAdmin: false);
        foreach (var request in ForAdministrators)
        {
            Assert.That((await SendAsync(request, user.ToString())).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
                $"{request.Method} {request.Path}");
        }
    }

    /// <summary>
    ///     A new write route must get into one of the two lists above, or declare no acting user on purpose.
    /// </summary>
    [Test]
    public void EveryWriteRouteIsTested()
    {
        var routes = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods
                .Where(method => method != "GET")
                .Select(method => $"{method} {Normalize(endpoint.RoutePattern.RawText!)}"));
        var tested = ForAdministrators.Concat(ForAnyUser).Select(request => $"{request.Method} {Normalize(request.Path)}");
        Assert.That(routes, Is.EquivalentTo(tested.Append("POST /api/users")));

        static string Normalize(string path) => System.Text.RegularExpressions.Regex
            .Replace(path.TrimEnd('/'), $@"\{{[^}}]+\}}|{AnyId}", "ID");
    }

    [Test]
    public async Task OnAnEmptyApplication_TheFirstAdministratorRegistersAndCreatesARoom()
    {
        var administrator = await RegisterAsync(isAdmin: true);
        var room = await SendAsync(ForAdministrators[0], administrator.ToString());
        Assert.That(room.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var user = await RegisterAsync(isAdmin: false);
        var draft = await SendAsync(ForAnyUser[0], user.ToString());
        var body = await draft.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(draft.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.GetProperty("organizerId").GetGuid(), Is.EqualTo(user));
        Assert.That(body.GetProperty("organizerName").GetString(), Is.EqualTo("Somebody"));
    }

    [Test]
    public async Task RegisteringWithoutAValidMailAddress_Is400()
    {
        var response = await _client.PostAsJsonAsync("/api/users", new { displayName = "Somebody", email = "nobody" });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task SampleUsers_AreRegisteredOnce_WithOneAdministrator()
    {
        await SampleUsers.RegisterAsync(_executor);
        await SampleUsers.RegisterAsync(_executor);
        Assert.That(SampleUsers.All.Count(user => user.IsAdmin), Is.EqualTo(1));
        var administrator = SampleUsers.All.Single(user => user.IsAdmin).UserId.ToString();
        Assert.That((await SendAsync(ForAdministrators[0], administrator)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private async Task<Guid> RegisterAsync(bool isAdmin)
    {
        var response = await _client.PostAsJsonAsync("/api/users",
            new { displayName = "Somebody", email = "somebody@example.com", department = "Sales", isAdmin });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetGuid();
    }

    private async Task<HttpResponseMessage> SendAsync((string Method, string Path, object? Body) request, string? actingUser)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Path);
        if (request.Body is not null)
        {
            message.Content = JsonContent.Create(request.Body);
        }

        if (actingUser is not null)
        {
            message.Headers.Add(ActingUser.HeaderName, actingUser);
        }

        return await _client.SendAsync(message);
    }
}
