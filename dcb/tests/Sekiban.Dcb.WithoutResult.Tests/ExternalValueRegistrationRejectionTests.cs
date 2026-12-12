using System.Text.Json.Serialization;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;

namespace Sekiban.Dcb.Tests.ExternalValueRejections
{
    [JsonSerializable(typeof(Fixtures.CustomValueProjector))]
    [JsonSerializable(typeof(Fixtures.FacadeCustomValueProjector))]
    internal partial class RejectionJsonContext : JsonSerializerContext;

    public class ExternalValueRegistrationRejectionTests
    {
        [Fact]
        public void DedicatedRegistrationRejectsCustomSerializationBeforeMutation()
        {
            var simple = new SimpleMultiProjectorTypes();
            var aot = new AotWithoutResultMultiProjectorTypes();
            foreach (var register in new Action[]
            {
                () => simple.RegisterProjectorWithExternalValues<Fixtures.CustomValueProjector>(),
                () => aot.RegisterProjectorWithExternalValues(RejectionJsonContext.Default.CustomValueProjector),
                () => simple.RegisterProjectorWithExternalValues<Fixtures.FacadeCustomValueProjector>(),
                () => aot.RegisterProjectorWithExternalValues(RejectionJsonContext.Default.FacadeCustomValueProjector)
            })
            {
                Assert.Contains("custom serialization", Assert.Throws<InvalidOperationException>(register).Message);
                Assert.False(simple.UsesExternalValues(Fixtures.FacadeCustomValueProjector.MultiProjectorName));
                Assert.False(aot.UsesExternalValues(Fixtures.FacadeCustomValueProjector.MultiProjectorName));
                Assert.Empty(simple.GetAllProjectorNames());
                Assert.Empty(aot.GetAllProjectorNames());
                Assert.False(simple.UsesExternalValues(Fixtures.CustomValueProjector.MultiProjectorName));
                Assert.False(aot.UsesExternalValues(Fixtures.CustomValueProjector.MultiProjectorName));
            }
        }

        [Fact]
        public void CustomSerializationAndExplicitCoreInterfaceRejectExternalValues()
        {
            var registry = new SimpleMultiProjectorTypes();
            Assert.Throws<InvalidOperationException>(() => registry.RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>());

            Assert.Contains("RegisterProjectorWithExternalValues", Assert.Throws<InvalidOperationException>(() =>
                ((ICoreMultiProjectorTypes)registry).RegisterProjectorWithCustomSerialization<Fixtures.CustomValueProjector>()).Message);
            var aot = new AotWithoutResultMultiProjectorTypes();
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
    public sealed record FacadeCustomValueProjector : IMultiProjectorWithExternalValues<FacadeCustomValueProjector>,
        IMultiProjectorWithCustomSerialization<FacadeCustomValueProjector>
    {
        public static string MultiProjectorName => "facade-custom-external";
        public static string MultiProjectorVersion => "1";
        public static FacadeCustomValueProjector GenerateInitialPayload() => new();
        public static FacadeCustomValueProjector Project(FacadeCustomValueProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => payload;
        public static SerializationResult Serialize(DcbDomainTypes domain, string threshold, FacadeCustomValueProjector payload) => throw new NotSupportedException();
        public static FacadeCustomValueProjector Deserialize(DcbDomainTypes domain, string threshold, ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }

    public sealed record CustomValueProjector : IMultiProjectorWithExternalValues<CustomValueProjector>,
        IMultiProjectorWithCustomSerialization<CustomValueProjector>, ICoreMultiProjectorWithExternalValues<CustomValueProjector>, ICoreMultiProjectorWithCustomSerialization<CustomValueProjector>
    {
        public static string MultiProjectorName => "custom-external";
        public static string MultiProjectorVersion => "1";
        public static CustomValueProjector GenerateInitialPayload() => new();
        public static CustomValueProjector Project(CustomValueProjector payload,
            Event ev, List<ITag> tags, DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) => payload;
        public static SerializationResult Serialize(DcbDomainTypes domain, string threshold, CustomValueProjector payload) => throw new NotSupportedException();
        public static CustomValueProjector Deserialize(DcbDomainTypes domain, string threshold, ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }
}
