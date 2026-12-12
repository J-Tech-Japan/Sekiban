using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.Tests.ExternalRuntime;
using Xunit;
namespace Sekiban.Dcb.Orleans.Tests;

public class ExternalValueRuntimeGuardTests
{
    [Fact]
    public void PublicPrimitiveAndHostRejectBeforeAccumulatorCreation()
    {
        var domain = DcbDomainTypesExtensions.Simple(b => b.MultiProjectorTypes
            .RegisterProjectorWithExternalValues<ExternalValueRuntimeTests.Projection>());
        var name = ExternalValueRuntimeTests.Projection.MultiProjectorName;
        var primitive = new NativeMultiProjectionProjectionPrimitive(domain);
        using var services = new ServiceCollection().BuildServiceProvider();
        foreach (var action in new Action[]
        {
            () => primitive.CreateAccumulator(name, "1"),
            () => new NativeProjectionActorHost(domain, services, primitive, name, new GeneralMultiProjectionActorOptions(), null)
        })
        {
            var error = Assert.Throws<NotSupportedException>(action);
            Assert.Contains(name, error.Message);
            Assert.Contains("Orleans runtime for external values is not available", error.Message);
        }
    }
}
