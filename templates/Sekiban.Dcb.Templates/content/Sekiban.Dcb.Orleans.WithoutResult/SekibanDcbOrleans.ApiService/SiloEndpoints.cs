using System.Net;
using System.Net.Sockets;
using Orleans.Configuration;

namespace SekibanDcbOrleans.ApiService;

/// <summary>Where a silo listens, and the address at which the other silos reach it.</summary>
internal static class SiloEndpoints
{
    public static void Configure(ISiloBuilder silo, IConfiguration configuration, IHostEnvironment environment)
    {
        if (configuration["WEBSITE_PRIVATE_IP"] is { Length: > 0 } appServiceIp &&
            configuration["WEBSITE_PRIVATE_PORTS"] is { Length: > 0 } appServicePorts)
        {
            // Azure App Service gives every instance an address in the virtual network and its own ports.
            var ports = appServicePorts.Split(',');
            if (ports.Length < 2)
            {
                throw new InvalidOperationException("The site needs two private ports (vnetPrivatePortsCount).");
            }

            Listen(silo, IPAddress.Parse(appServiceIp), int.Parse(ports[0]), int.Parse(ports[1]));
            return;
        }

        if (environment.IsDevelopment())
        {
            // Always the same ports: a restarted silo replaces its old entry in the membership table.
            silo.ConfigureEndpoints(
                IPAddress.Loopback, EndpointOptions.DEFAULT_SILO_PORT, EndpointOptions.DEFAULT_GATEWAY_PORT);
            return;
        }

        // Aspire opens the ports in Orleans:Endpoints for Azure Container Apps.
        Listen(
            silo,
            GetPrivateIpAddress(),
            configuration.GetValue("Orleans:Endpoints:SiloPort", EndpointOptions.DEFAULT_SILO_PORT),
            configuration.GetValue("Orleans:Endpoints:GatewayPort", EndpointOptions.DEFAULT_GATEWAY_PORT));
    }

    private static void Listen(ISiloBuilder silo, IPAddress advertisedIp, int siloPort, int gatewayPort) =>
        silo.Configure<EndpointOptions>(options =>
        {
            options.AdvertisedIPAddress = advertisedIp;
            options.SiloPort = siloPort;
            options.GatewayPort = gatewayPort;
            options.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, siloPort);
            options.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, gatewayPort);
        });

    private static IPAddress GetPrivateIpAddress() =>
        Array.Find(
            Dns.GetHostAddresses(Dns.GetHostName()),
            address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)) ??
        IPAddress.Loopback;
}
