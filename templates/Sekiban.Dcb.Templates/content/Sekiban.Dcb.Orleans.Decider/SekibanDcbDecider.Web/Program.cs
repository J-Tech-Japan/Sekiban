using Microsoft.AspNetCore.Components.Web;
using SekibanDcbOrleans.Web;
using SekibanDcbOrleans.Web.Components;

var builder = WebApplication.CreateBuilder(args);

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();

// Add services to the container.
builder.Services
    .AddRazorComponents()
    .AddInteractiveServerComponents()
    .RegisterPersistentService<ActingUser>(RenderMode.InteractiveServer);

// The browser calls only this server. This server calls the API.
builder.Services.AddScoped<BrowserTime>();
builder.Services.AddScoped<ActingUser>();
builder.Services.AddScoped<UserDirectory>();

var api = new Uri("https+http://apiservice");
builder.Services.AddHttpClient<WeatherApiClient>(client => client.BaseAddress = api);
builder.Services.AddHttpClient<StudentApiClient>(client => client.BaseAddress = api);
builder.Services.AddHttpClient<ClassRoomApiClient>(client => client.BaseAddress = api);
builder.Services.AddHttpClient<EnrollmentApiClient>(client => client.BaseAddress = api);
builder.Services.AddHttpClient<MeetingRoomApiClient>(client => client.BaseAddress = api);
// An event stream stays open, so the time limits for requests do not fit.
#pragma warning disable EXTEXP0001 // RemoveAllResilienceHandlers is marked as experimental
builder.Services
    .AddHttpClient<EventStreamClient>(client =>
    {
        client.BaseAddress = api;
        client.Timeout = Timeout.InfiniteTimeSpan;
    })
    .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<global::SekibanDcbOrleans.Web.Components.App>().AddInteractiveServerRenderMode();

ActingUser.MapEndpoint(app);

app.MapDefaultEndpoints();

app.Run();