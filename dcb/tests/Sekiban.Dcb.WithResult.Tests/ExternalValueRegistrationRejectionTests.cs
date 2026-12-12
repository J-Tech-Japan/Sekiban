using System.Text.Json.Serialization;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;
using ResultBoxes;

namespace Sekiban.Dcb.Tests.ExternalValueRejections
{
    [JsonSerializable(typeof(Fixtures.CustomValueProjector))]
    [JsonSerializable(typeof(Fixtures.CoreCustomValueProjector))]
    internal partial class RejectionJsonContext : JsonSerializerContext;

    public class ExternalValueRegistrationRejectionTests
    {
        [Fact]
        public void DedicatedRegistrationRejectsCustomSerializationBeforeMutation()
        {
            var simple = new SimpleMultiProjectorTypes();
            var aot = new AotMultiProjectorTypes();
            foreach (var register in new Action[]
            {
                () => simple.RegisterProjectorWithExternalValues<Fixtures.CustomValueProjector>(),
                () => aot.RegisterProjectorWithExternalValues(RejectionJsonContext.Default.CustomValueProjector)
            })
            {
                Assert.Contains("custom serialization", Assert.Throws<InvalidOperationException>(register).Message);
                Assert.Empty(simple.GetAllProjectorNames());
                Assert.Empty(aot.GetAllProjectorNames());
                Assert.False(simple.UsesExternalValues(Fixtures.CustomValueProjector.MultiProjectorName));
                Assert.False(aot.UsesExternalValues(Fixtures.CustomValueProjector.MultiProjectorName));
            }
        }

        [Fact]
        public void CoreDedicatedRegistrationRejectsCustomSerializationBeforeMutation()
        {
            var coreType = typeof(SimpleMultiProjectorTypesBase).Assembly.GetType("Sekiban.Dcb.Domains.SimpleMultiProjectorTypes")!;
            var simple = (ICoreMultiProjectorTypes)Activator.CreateInstance(coreType, nonPublic: true)!;
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => coreType.GetMethod("RegisterProjectorWithExternalValues")!
                .MakeGenericMethod(typeof(Fixtures.CoreCustomValueProjector)).Invoke(simple, null));
            Assert.Contains("custom serialization", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
            Assert.Empty(simple.GetAllProjectorNames());
            Assert.False(((IExternalValueMultiProjectorTypes)simple).UsesExternalValues(Fixtures.CoreCustomValueProjector.MultiProjectorName));

            var aot = new AotMultiProjectorTypes();
            Assert.Contains("custom serialization", Assert.Throws<InvalidOperationException>(() =>
                aot.RegisterProjectorWithExternalValues(RejectionJsonContext.Default.CoreCustomValueProjector)).Message);
            Assert.Empty(aot.GetAllProjectorNames());
            Assert.False(aot.UsesExternalValues(Fixtures.CoreCustomValueProjector.MultiProjectorName));
        }

        [Fact]
        public void CustomSerializationAndExplicitCoreInterfaceRejectExternalValues()
        {
            var registry = new SimpleMultiProjectorTypes();
            Assert.False(registry.RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>().IsSuccess);
            Assert.False(registry.RegisterProjectorWithCustomSerializationWithoutResult<Fixtures.CustomValueProjector>().IsSuccess);

            Assert.Contains("RegisterProjectorWithExternalValues", Assert.Throws<InvalidOperationException>(() =>
                ((ICoreMultiProjectorTypes)registry).RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>()).Message);
            var aot = new AotMultiProjectorTypes();
            Assert.Throws<InvalidOperationException>(() =>
                ((ICoreMultiProjectorTypes)aot).RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>());
        }

        [Fact]
        public void AssemblyScanExplicitlyRejectsCustomExternalProjector()
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                DcbDomainTypesExtensions.Simple(builder => builder.AddMultiProjectorsFromNamespace(
                    typeof(Fixtures.CustomValueProjector).Assembly, typeof(Fixtures.CustomValueProjector).Namespace!)));
            Assert.Contains("custom serialization", error.Message);
        }

        [Fact]
        public void AllProtectedRegistrationHelpersRejectExternalValues()
        {
            var registry = new ProtectedRegistry();
            foreach (var action in registry.RegistrationPaths())
            {
                Assert.Contains("RegisterProjectorWithExternalValues", Assert.Throws<InvalidOperationException>(action).Message);
                Assert.False(registry.UsesExternalValues(Fixtures.CustomValueProjector.MultiProjectorName));
                Assert.Empty(registry.GetAllProjectorNames());
            }
        }

        private sealed class ProtectedRegistry : SimpleMultiProjectorTypesBase
        {
            public IEnumerable<Action> RegistrationPaths()
            {
                yield return () => RegisterCoreProjector<Fixtures.CustomValueProjector>();
                yield return () => RegisterProjectorEntry<Fixtures.CustomValueProjector>(
                    "external", "1", () => new Fixtures.CustomValueProjector(), (_, _, _, _, _) => new Fixtures.CustomValueProjector());
                yield return () => RegisterCustomSerializedProjector<Fixtures.CustomValueProjector>(
                    "external", "1", () => new Fixtures.CustomValueProjector(), (_, _, _, _, _) => new Fixtures.CustomValueProjector(),
                    (_, _, _) => throw new NotSupportedException(), (_, _, _) => throw new NotSupportedException());
                yield return () => RegisterCoreProjectorWithCustomSerialization<Fixtures.CustomValueProjector>();
                yield return () => ((ICoreMultiProjectorTypes)this).RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>();
            }
        }
    }
}

namespace Sekiban.Dcb.Tests.ExternalValueRejections.Fixtures
{
    public sealed record CoreCustomValueProjector : ICoreMultiProjectorWithExternalValues<CoreCustomValueProjector>,
        ICoreMultiProjectorWithCustomSerialization<CoreCustomValueProjector>
    {
        public static string MultiProjectorName => "core-custom-external";
        public static string MultiProjectorVersion => "1";
        public static CoreCustomValueProjector GenerateInitialPayload() => new();
        public static CoreCustomValueProjector Project(CoreCustomValueProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => payload;
        public static SerializationResult Serialize(DcbDomainTypes domain, string threshold, CoreCustomValueProjector payload) => throw new NotSupportedException();
        public static CoreCustomValueProjector Deserialize(DcbDomainTypes domain, string threshold, ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }

    public sealed record CustomValueProjector : IMultiProjectorWithExternalValues<CustomValueProjector>,
        IMultiProjectorWithCustomSerialization<CustomValueProjector>
    {
        public static string MultiProjectorName => "custom-external";
        public static string MultiProjectorVersion => "1";
        public static CustomValueProjector GenerateInitialPayload() => new();
        public static ResultBox<CustomValueProjector> Project(CustomValueProjector payload,
            Event ev, List<ITag> tags, DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => payload;
        public static SerializationResult Serialize(DcbDomainTypes domain, string threshold, CustomValueProjector payload) => throw new NotSupportedException();
        public static CustomValueProjector Deserialize(DcbDomainTypes domain, string threshold, ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }
}
