using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Runtime.Native;
using Sekiban.Dcb.Tests.ExternalRuntime;
using Xunit;
namespace Sekiban.Dcb.Orleans.Tests;

public class ExternalValueRuntimeGuardTests
{
    [Fact]
    public void PrimitiveRejectsAndHostRequiresRegistry()
    {
        var domain = DcbDomainTypesExtensions.Simple(b => b.MultiProjectorTypes
            .RegisterProjectorWithExternalValues<ExternalValueRuntimeTests.Projection>());
        var name = ExternalValueRuntimeTests.Projection.MultiProjectorName;
        var primitive = new NativeMultiProjectionProjectionPrimitive(domain);
        using var services = new ServiceCollection().BuildServiceProvider();
        var error = Assert.Throws<NotSupportedException>(() => primitive.CreateAccumulator(name, "1"));
        Assert.Contains(name, error.Message);
        Assert.Contains("GeneralMultiProjectionActor", error.Message);
        Assert.Throws<InvalidOperationException>(() =>
            new NativeProjectionActorHostFactory(domain, services, primitive).Create(name));
    }
}
