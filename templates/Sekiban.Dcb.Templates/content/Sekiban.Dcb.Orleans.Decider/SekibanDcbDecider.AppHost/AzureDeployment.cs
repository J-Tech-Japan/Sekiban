using System.Net;
using System.Net.Sockets;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.AppContainers;
using Aspire.Hosting.Dotnet;
//#if (react)
using Aspire.Hosting.JavaScript;
//#endif
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.AppService;
using Azure.Provisioning.EventHubs;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Network;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.PrivateDns;
using Azure.Provisioning.Resources;
//#if (sqlserver)
using Azure.Provisioning.Roles;
using Azure.Provisioning.Sql;
//#endif
using Azure.Provisioning.Storage;
using Microsoft.Extensions.Configuration;

#pragma warning disable ASPIREAZURE003, AZPROVISION001 // Virtual networks and private endpoints are marked as experimental.

namespace SekibanDcbDecider.AppHost;

/// <summary>
///     The Azure side of the AppHost. It is used only by <c>aspire deploy</c> and <c>aspire publish</c>;
///     a local run never comes here. The settings are in the section <c>Azure deployment</c> of the README.
/// </summary>
internal sealed class AzureDeployment(
    IResourceBuilder<AzureContainerAppEnvironmentResource> containerApps,
    IReadOnlyList<string> allowedIpRanges)
{
    private const string ApiOnContainerApps = "aca";
    private const string ApiOnAppService = "appservice-api";
    private static readonly string[] AppServicePlans = ["B1", "B2", "P0v3"];
    private static readonly string[] EventHubsTiers = ["Basic", "Standard"];
    //#if (sqlserver)
    private static readonly string[] SqlDatabaseSizes = ["Basic", "S0", "S1", "S2"];
    //#endif

    public static AzureDeployment Configure(
        IDistributedApplicationBuilder builder,
        IResourceBuilder<AzureStorageResource> storage,
        //#if (sqlserver)
        IResourceBuilder<AzureSqlServerResource> sqlServer,
        //#else
        IResourceBuilder<AzurePostgresFlexibleServerResource> postgres,
        //#endif
        Stack stack,
        IResourceBuilder<DotnetProjectResource> api)
    {
        var settings = builder.Configuration.GetSection("AzureDeployment");
        var shape = settings["Shape"] ?? ApiOnContainerApps;
        if (shape is not (ApiOnContainerApps or ApiOnAppService))
        {
            throw new InvalidOperationException(
                $"AzureDeployment:Shape is '{shape}'. Use '{ApiOnContainerApps}' or '{ApiOnAppService}'.");
        }

        var allowedIpRanges = ReadAllowedIpRanges(settings);
        var network = builder.AddAzureVirtualNetwork("network");
        var containerApps = builder.AddAzureContainerAppEnvironment("apps")
            .WithDelegatedSubnet(network.AddSubnet("container-apps", "10.0.0.0/23"));
        var privateEndpoints = network.AddSubnet("private-endpoints", "10.0.2.0/24");

        // The databases have no public address. Only this network reaches them.
        //#if (sqlserver)
        ConfigureSqlServer(builder, sqlServer, settings["SqlDatabaseSize"] ?? SqlDatabaseSizes[0], api);
        privateEndpoints.AddPrivateEndpoint(sqlServer);
        if (stack.Postgres is { } postgres)
        {
            privateEndpoints.AddPrivateEndpoint(postgres);
        }

        //#else
        privateEndpoints.AddPrivateEndpoint(postgres);
        //#endif
        if (stack.Cosmos is { } cosmos)
        {
            privateEndpoints.AddPrivateEndpoint(cosmos);
        }

        if (stack.EventHubs is { } eventHubs)
        {
            ConfigureEventHubs(eventHubs, settings["EventHubsTier"] ?? EventHubsTiers[0], privateEndpoints);
        }

        storage.ConfigureInfrastructure(infrastructure =>
            infrastructure.GetProvisionableResources().OfType<StorageAccount>().Single().Sku =
                new StorageSku { Name = StorageSkuName.StandardLrs });

        if (shape == ApiOnAppService)
        {
            DeployApiToAppService(builder, settings["AppServicePlan"] ?? AppServicePlans[0], network, privateEndpoints, containerApps, api);
        }
        else
        {
            api.WithComputeEnvironment(containerApps);
        }

        return new AzureDeployment(containerApps, allowedIpRanges);
    }

    //#if (blazor)
    /// <summary>The application with the pages is the only one with a public address.</summary>
    public void AddPages(IResourceBuilder<DotnetProjectResource> pages) =>
        pages.WithComputeEnvironment(containerApps).PublishAsAzureContainerApp((_, app) => RestrictAccess(app));

    //#endif
    //#if (react)
    /// <summary>The application with the pages is the only one with a public address.</summary>
    public void AddPages(IResourceBuilder<NextJsAppResource> pages) =>
        pages.WithComputeEnvironment(containerApps).PublishAsAzureContainerApp((_, app) => RestrictAccess(app));

    //#endif
    //#if (sqlserver)
    private static void ConfigureSqlServer(
        IDistributedApplicationBuilder builder,
        IResourceBuilder<AzureSqlServerResource> sqlServer,
        string size,
        IResourceBuilder<DotnetProjectResource> api)
    {
        if (!SqlDatabaseSizes.Contains(size))
        {
            throw new InvalidOperationException(
                $"AzureDeployment:SqlDatabaseSize is '{size}'. Use one of: {string.Join(", ", SqlDatabaseSizes)}.");
        }

        // The server knows only one login, the identity of the API. It is the administrator, so no script has to run
        // inside the network to create a user for it.
        var identity = builder.AddAzureUserAssignedIdentity("apiservice-identity");
        api.WithAzureUserAssignedIdentity(identity);
        sqlServer.ClearDefaultRoleAssignments();
        sqlServer.ConfigureInfrastructure(infrastructure =>
        {
            var resources = infrastructure.GetProvisionableResources().ToList();
            var administrators = resources.OfType<SqlServer>().Single().Administrators;
            administrators.Login = identity.Resource.PrincipalName.AsProvisioningParameter(infrastructure);
            administrators.Sid = identity.Resource.PrincipalId.AsProvisioningParameter(infrastructure);
            // Aspire adds an administrator of its own, which nothing uses here.
            infrastructure.Remove(resources.OfType<UserAssignedIdentity>().Single());

            var database = resources.OfType<SqlDatabase>().Single();
            database.Sku = new SqlSku { Name = size, Tier = size == "Basic" ? "Basic" : "Standard" };
            database.UseFreeLimit.ClearValue();
            database.FreeLimitExhaustionBehavior.ClearValue();
        });
    }

    //#endif
    private static void ConfigureEventHubs(
        IResourceBuilder<AzureEventHubsResource> eventHubs,
        string tier,
        IResourceBuilder<AzureSubnetResource> privateEndpoints)
    {
        if (!EventHubsTiers.Contains(tier))
        {
            throw new InvalidOperationException(
                $"AzureDeployment:EventHubsTier is '{tier}'. Use one of: {string.Join(", ", EventHubsTiers)}.");
        }

        // Basic has a public address and no private endpoint. Only the identity of the API gets access; keys are off.
        if (tier == "Standard")
        {
            privateEndpoints.AddPrivateEndpoint(eventHubs);
        }

        eventHubs.ConfigureInfrastructure(infrastructure =>
        {
            infrastructure.GetProvisionableResources().OfType<EventHubsNamespace>().Single().Sku = new EventHubsSku
            {
                Name = tier == "Standard" ? EventHubsSkuName.Standard : EventHubsSkuName.Basic,
                Tier = tier == "Standard" ? EventHubsSkuTier.Standard : EventHubsSkuTier.Basic,
                Capacity = 1
            };
            // One day, the most that Basic keeps. A silo that was down longer reads the event store instead.
            infrastructure.GetProvisionableResources().OfType<EventHub>().Single().RetentionDescription =
                new RetentionDescription { CleanupPolicy = CleanupPolicyRetentionDescription.Delete, RetentionTimeInHours = 24 };
        });
    }

    private static void DeployApiToAppService(
        IDistributedApplicationBuilder builder,
        string plan,
        IResourceBuilder<AzureVirtualNetworkResource> network,
        IResourceBuilder<AzureSubnetResource> privateEndpoints,
        IResourceBuilder<AzureContainerAppEnvironmentResource> containerApps,
        IResourceBuilder<DotnetProjectResource> api)
    {
        if (!AppServicePlans.Contains(plan))
        {
            throw new InvalidOperationException(
                $"AzureDeployment:AppServicePlan is '{plan}'. Use one of: {string.Join(", ", AppServicePlans)}.");
        }

        var appService = builder.AddAzureAppServiceEnvironment("api-plan")
            .WithDashboard(false)
            .WithDelegatedSubnet(network.AddSubnet("app-service", "10.0.3.0/24"));
        appService.ConfigureInfrastructure(infrastructure =>
        {
            var resource = infrastructure.GetProvisionableResources().OfType<AppServicePlan>().Single();
            resource.Sku = new AppServiceSkuDescription { Name = plan };
            // Only the API runs on this plan, and the Basic plans have no scaling per application.
            resource.IsPerSiteScaling = false;
        });

        // App Service has no additional TCP endpoints. The silos use the private ports of the site instead
        // (WEBSITE_PRIVATE_IP and WEBSITE_PRIVATE_PORTS).
        foreach (var endpoint in api.Resource.Annotations.OfType<EndpointAnnotation>()
                     .Where(endpoint => endpoint.Name.StartsWith("orleans-", StringComparison.Ordinal)).ToList())
        {
            api.Resource.Annotations.Remove(endpoint);
        }

        api.WithComputeEnvironment(appService)
            .WithExternalHttpEndpoints()
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables.Remove("Orleans__Endpoints__SiloPort");
                context.EnvironmentVariables.Remove("Orleans__Endpoints__GatewayPort");
            })
            .PublishAsAzureAppServiceWebsite((infrastructure, site) =>
            {
                site.SiteConfig.NumberOfWorkers.ClearValue();
                site.SiteConfig.VnetPrivatePortsCount = 2;
                site.SiteConfig.IsAlwaysOn = true;
                site.SiteConfig.HealthCheckPath = "/health";
                site.PublicNetworkAccess = "Disabled";
                AddPrivateEndpoint(infrastructure, network, privateEndpoints, site);
                // The site is private, also its page with the logs. They go to the workspace of the Container Apps.
                infrastructure.Add(new ConsoleLogs(
                    "apiLogs",
                    site,
                    containerApps.GetOutput("AZURE_LOG_ANALYTICS_WORKSPACE_ID").AsProvisioningParameter(infrastructure)));
            });
    }

    // The front end reaches the API through this endpoint. The public address of the site answers 403.
    private static void AddPrivateEndpoint(
        AzureResourceInfrastructure infrastructure,
        IResourceBuilder<AzureVirtualNetworkResource> network,
        IResourceBuilder<AzureSubnetResource> subnet,
        WebSite site)
    {
        var zone = new PrivateDnsZone("apiDnsZone")
        {
            Name = "privatelink.azurewebsites.net",
            Location = new AzureLocation("global")
        };
        var link = new VirtualNetworkLink("apiDnsLink")
        {
            Name = "api",
            Parent = zone,
            Location = new AzureLocation("global"),
            RegistrationEnabled = false,
            VirtualNetworkId = network.Resource.Id.AsProvisioningParameter(infrastructure)
        };
        var endpoint = new PrivateEndpoint("apiPrivateEndpoint")
        {
            Subnet = new SubnetResource("apiPrivateEndpointSubnet") { Id = subnet.Resource.Id.AsProvisioningParameter(infrastructure) },
            PrivateLinkServiceConnections =
            {
                new NetworkPrivateLinkServiceConnection { Name = "api", PrivateLinkServiceId = site.Id, GroupIds = { "sites" } }
            }
        };
        var records = new PrivateDnsZoneGroup("apiDnsRecords")
        {
            Name = "default",
            Parent = endpoint,
            PrivateDnsZoneConfigs = { new PrivateDnsZoneConfig { Name = "api", PrivateDnsZoneId = zone.Id } }
        };
        infrastructure.Add(zone);
        infrastructure.Add(link);
        infrastructure.Add(endpoint);
        infrastructure.Add(records);
    }

    private void RestrictAccess(ContainerApp app)
    {
        var ingress = app.Configuration.Ingress;
        //#if (blazor)
        // Blazor keeps a connection to one replica.
        ingress.StickySessionsAffinity = StickySessionAffinity.Sticky;
        //#endif
        for (var i = 0; i < allowedIpRanges.Count; i++)
        {
            ingress.IPSecurityRestrictions.Add(new ContainerAppIPSecurityRestrictionRule
            {
                Name = $"allowed-{i + 1}",
                IPAddressRange = allowedIpRanges[i],
                Action = ContainerAppIPRuleAction.Allow
            });
        }
    }

    private static List<string> ReadAllowedIpRanges(IConfigurationSection settings)
    {
        var ranges = settings.GetSection("AllowedIpRanges").Get<List<string>>() ?? [];
        if (ranges.Count == 0)
        {
            throw new InvalidOperationException(
                "Set AzureDeployment:AllowedIpRanges to the IPv4 ranges that may open the pages, for example " +
                "\"203.0.113.7/32\". The application has no login. Use \"0.0.0.0/0\" only when everybody may use it.");
        }

        foreach (var range in ranges)
        {
            if (!IPNetwork.TryParse(range, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new InvalidOperationException(
                    $"AzureDeployment:AllowedIpRanges has '{range}'. Container Apps accepts IPv4 ranges such as \"203.0.113.0/24\".");
            }
        }

        return ranges;
    }
}

/// <summary>
///     Sends what a site writes to its console to a Log Analytics workspace. Azure.Provisioning has no class for it.
/// </summary>
internal sealed class ConsoleLogs(string bicepIdentifier, WebSite site, ProvisioningParameter workspaceId)
    : ProvisionableResource(bicepIdentifier, "Microsoft.Insights/diagnosticSettings", "2021-05-01-preview")
{
    protected override void DefineProvisionableProperties()
    {
        DefineProperty<string>("Name", ["name"], defaultValue: "console-logs");
        DefineProperty<object>("Scope", ["scope"], defaultValue: new IdentifierExpression(site.BicepIdentifier));
        DefineProperty<string>("WorkspaceId", ["properties", "workspaceId"], defaultValue: workspaceId);
        DefineProperty<object>("Logs", ["properties", "logs"], defaultValue: new ArrayExpression(new ObjectExpression(
            new PropertyExpression("category", "AppServiceConsoleLogs"),
            new PropertyExpression("enabled", new BoolLiteralExpression(true)))));
    }
}
