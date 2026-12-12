using System.Text.Json;
using System.Text.Json.Serialization;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Testing;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb;
namespace Sekiban.Dcb.Tests.ExternalValues;

using ResultBoxes;

[Collection("External value global bypass")]
public class ExternalValueProjectorTests
{
    public sealed record ValueProjector(int Count = 0) : IMultiProjectorWithExternalValues<ValueProjector>
    {
        public ValueProjector() : this(0) { }
        public static string MultiProjectorName => "ExternalValueProjector";
        public static string MultiProjectorVersion => "1";
        public static ValueProjector GenerateInitialPayload() => new();
        public static ResultBox<ValueProjector> Project(
            ValueProjector payload, Event ev, List<ITag> tags, DcbDomainTypes domainTypes,
            SortableUniqueId safeWindowThreshold, IExternalValueAccessor externalValues) =>
            new ValueProjector(int.Parse(externalValues.GetString(new("values", "count"))!));
    }
    [Fact]
    public void SixArgumentOnlyProjectorCompiles() => Assert.NotNull(ValueProjector.GenerateInitialPayload());

    public sealed record CoreValueProjector : ICoreMultiProjectorWithExternalValues<CoreValueProjector>
    {
        public static string MultiProjectorName => "CoreExternalValueProjector";
        public static string MultiProjectorVersion => "1";
        public static CoreValueProjector GenerateInitialPayload() => new();
        public static CoreValueProjector Project(CoreValueProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold, IExternalValueAccessor externalValues) => payload;
    }


    [Fact]
    public void InterfaceDefaultsRejectFiveArgumentProjection()
    {
        Assert.Throws<NotSupportedException>(() => ProjectFacade<ValueProjector>());
        Assert.Throws<NotSupportedException>(() => ProjectCore<ValueProjector>());
        Assert.Throws<NotSupportedException>(() => ProjectCore<CoreValueProjector>());
    }

    private static ResultBox<T> ProjectFacade<T>() where T : IMultiProjector<T> =>
        T.Project(T.GenerateInitialPayload(), null!, [], null!, SortableUniqueId.MinValue);

    private static T ProjectCore<T>() where T : ICoreMultiProjector<T> =>
        T.Project(T.GenerateInitialPayload(), null!, [], null!, SortableUniqueId.MinValue);

    [Fact]
    public void SimpleRegistrationProjectsAndRejectsLegacyPath()
    {
        var registry = new SimpleMultiProjectorTypes();
        registry.RegisterProjectorWithExternalValues<ValueProjector>();
        CheckRegistry(registry);
        Assert.Throws<InvalidOperationException>(() => registry.RegisterProjector<ValueProjector>());
        Assert.Throws<InvalidOperationException>(() => registry.RegisterProjectorWithoutResult<ValueProjector>());
    }

    [Fact]
    public void AotRegistrationProjectsAndRejectsLegacyPathEvenWithBypass()
    {
        var registry = new AotMultiProjectorTypes();
        registry.RegisterProjectorWithExternalValues(ExternalValueTestJsonContext.Default.ValueProjector);
        Assert.Throws<InvalidOperationException>(() => registry.RegisterProjector(ExternalValueTestJsonContext.Default.ValueProjector));
        var originalBypass = AotMultiProjectorTypes.GetDebugBypassProject();
        AotMultiProjectorTypes.SetDebugBypassProject(true);
        try { CheckRegistry(registry); }
        finally { AotMultiProjectorTypes.SetDebugBypassProject(originalBypass); }
    }

    private static void CheckRegistry(ICoreMultiProjectorTypes registry)
    {
        var capability = Assert.IsAssignableFrom<IExternalValueMultiProjectorTypes>(registry);
        var name = ValueProjector.MultiProjectorName;
        var payload = registry.GenerateInitialPayload(name);
        var domain = DcbDomainTypesExtensions.Simple(_ => { });
        Assert.True(capability.UsesExternalValues(name));
        Assert.False(capability.UsesExternalValues("unknown"));
        Assert.Equal(42, Assert.IsType<ValueProjector>(capability.ProjectWithExternalValues(name, payload, null!, [], domain,
            SortableUniqueId.MinValue, new TestAccessor())).Count);
        Assert.Throws<NotSupportedException>(() => registry.Project(name, payload, null!, [], domain, SortableUniqueId.MinValue));
        Assert.Throws<InvalidOperationException>(() => capability.ProjectWithExternalValues("unknown", payload,
            null!, [], domain, SortableUniqueId.MinValue, new TestAccessor()));
        var bytes = registry.Serialize(name, domain, SortableUniqueId.MinValue.Value, payload);
        Assert.IsType<ValueProjector>(registry.Deserialize(name, domain, SortableUniqueId.MinValue.Value, bytes.Data));
    }

    [Fact]
    public void AssemblyScanRoutesAndActorRejectsExternalProjector()
    {
        var domain = DcbDomainTypesExtensions.Simple(builder =>
            builder.AddMultiProjectorsFromNamespace(typeof(ValueProjector).Assembly, typeof(ValueProjector).Namespace!));
        Assert.True(((IExternalValueMultiProjectorTypes)domain.MultiProjectorTypes).UsesExternalValues(ValueProjector.MultiProjectorName));
        var error = Assert.Throws<InvalidOperationException>(() => new GeneralMultiProjectionActor(domain, ValueProjector.MultiProjectorName));
        Assert.Contains(ValueProjector.MultiProjectorName, error.Message);
        Assert.Contains("ExternalValueProviders", error.Message);
        Assert.NotNull(new GeneralMultiProjectionActor(domain, OrdinaryProjector.MultiProjectorName));
    }


    public sealed record OrdinaryProjector : IMultiProjector<OrdinaryProjector>
    {
        public static string MultiProjectorName => "ordinary";
        public static string MultiProjectorVersion => "1";
        public static OrdinaryProjector GenerateInitialPayload() => new();
        public static ResultBox<OrdinaryProjector> Project(
            OrdinaryProjector payload, Event ev, List<ITag> tags, DcbDomainTypes domain,
            SortableUniqueId threshold) => payload;
    }


    [Fact]
    public void CoreLineageRegistersInCoreSimpleAndAot()
    {
        var coreRegistryType = typeof(SimpleMultiProjectorTypesBase).Assembly.GetType("Sekiban.Dcb.Domains.SimpleMultiProjectorTypes")!;
        var simple = (ICoreMultiProjectorTypes)Activator.CreateInstance(coreRegistryType, nonPublic: true)!;
        coreRegistryType.GetMethod("RegisterProjectorWithExternalValues")!.MakeGenericMethod(typeof(CoreValueProjector)).Invoke(simple, null);
        var aot = new AotMultiProjectorTypes();
        aot.RegisterProjectorWithExternalValues(ExternalValueTestJsonContext.Default.CoreValueProjector);
        foreach (var registry in new[] { simple, aot })
        {
            var capability = (IExternalValueMultiProjectorTypes)registry;
            var payload = CoreValueProjector.GenerateInitialPayload();
            var domain = DcbDomainTypesExtensions.Simple(_ => { });
            Assert.True(capability.UsesExternalValues(CoreValueProjector.MultiProjectorName));
            Assert.Same(payload, capability.ProjectWithExternalValues(CoreValueProjector.MultiProjectorName,
                payload, null!, [], domain, SortableUniqueId.MinValue, new TestAccessor()));
            Assert.Throws<NotSupportedException>(() => registry.Project(CoreValueProjector.MultiProjectorName,
                payload, null!, [], domain, SortableUniqueId.MinValue));
        }
        foreach (var method in new[] { "RegisterProjector", "RegisterProjectorWithoutResult" })
        {
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                coreRegistryType.GetMethod(method)!.MakeGenericMethod(typeof(CoreValueProjector)).Invoke(simple, null));
            Assert.IsType<InvalidOperationException>(error.InnerException);
        }
        Assert.Throws<InvalidOperationException>(() => aot.RegisterProjector(ExternalValueTestJsonContext.Default.CoreValueProjector));
    }

    private sealed class TestAccessor : IExternalValueAccessor
    {
        public ExternalValue Get(ExternalValueRef reference) => ExternalValue.Present("42");
    }
}


[JsonSerializable(typeof(ExternalValueProjectorTests.ValueProjector))]
[JsonSerializable(typeof(ExternalValueProjectorTests.CoreValueProjector))]
internal partial class ExternalValueTestJsonContext : JsonSerializerContext;

[CollectionDefinition("External value global bypass", DisableParallelization = true)]
public sealed class ExternalValueGlobalBypassCollection;
