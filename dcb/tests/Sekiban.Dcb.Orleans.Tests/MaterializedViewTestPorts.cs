using System.Net;
using System.Net.Sockets;
using Orleans.TestingHost;

namespace Sekiban.Dcb.Testing;

// Single-silo tests can ask the OS for free loopback ports without enumerating every TCP listener
// (BsdIPGlobalProperties.GetActiveTcpListeners can overflow in a sandbox).
internal sealed class MaterializedViewTestPorts : ITestClusterPortAllocator
{
    public (int, int) AllocateConsecutivePortPairs(int numPorts)
    {
        using var silo = new TcpListener(IPAddress.Loopback, 0);
        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        silo.Start();
        gateway.Start();
        return (((IPEndPoint)silo.LocalEndpoint).Port, ((IPEndPoint)gateway.LocalEndpoint).Port);
    }

    public void Dispose() { }
}
