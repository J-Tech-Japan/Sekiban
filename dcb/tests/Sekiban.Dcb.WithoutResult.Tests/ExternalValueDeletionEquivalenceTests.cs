using System.Text.Json;
using System.Text.Json.Serialization;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.Testing;
namespace Sekiban.Dcb.Tests.DeletionEquivalence;

public class ExternalValueDeletionEquivalenceTests
{
    private static readonly ExternalValueRef Deleted = new("values", "deleted");
    private static readonly ExternalValueRef Retained = new("values", "retained");

    [Fact]
    public void CorrectProjectorPassesAndDependentProjectorFails()
    {
        var domain = DcbDomainTypesExtensions.Simple(_ => { });
        var events = new[] { MakeEvent(new ReferencingEvent(false)) };
        var deletion = MakeEvent(new ReferencingEvent(true));
        var values = new Dictionary<ExternalValueRef, ExternalValue>
        {
            [Deleted] = ExternalValue.Present("personal"),
            [Retained] = ExternalValue.Present("retained")
        };
        ExternalValueDeletionEquivalence.AssertEquivalent<GoodProjector>(
            events, deletion, [Deleted], values, domain, new JsonSerializerOptions());
        ExternalValueDeletionEquivalence.AssertEquivalent<GoodProjector>(
            events, deletion, [Deleted], values, domain, DeletionJsonContext.Default.GoodProjector);
        ExternalValueDeletionEquivalence.AssertEquivalent(
            events, deletion, [Deleted], values, domain, IndependentProjector.GenerateInitialPayload,
            IndependentProjector.Project, new JsonSerializerOptions());
        var error = Assert.Throws<InvalidOperationException>(() =>
            ExternalValueDeletionEquivalence.AssertEquivalent<BadProjector>(
                events, deletion, [Deleted], values, domain, new JsonSerializerOptions()));
        Assert.Contains("A:", error.Message);
        Assert.Contains("B:", error.Message);
    }

    [Fact]
    public void AccessorRejectsUndeclaredAndMissingRefs()
    {
        var domain = DcbDomainTypesExtensions.Simple(_ => { });
        var deletion = MakeEvent(new ReferencingEvent(true));
        var values = new Dictionary<ExternalValueRef, ExternalValue> { [Deleted] = ExternalValue.Present("value") };
        Assert.Throws<ExternalValueUnavailableException>(() => ExternalValueDeletionEquivalence.AssertEquivalent<GoodProjector>(
            [], deletion, [Deleted], values, domain));
        Assert.Throws<InvalidOperationException>(() => ExternalValueDeletionEquivalence.AssertEquivalent<UndeclaredProjector>(
            [], deletion, [Deleted], values, domain));
    }

    private static Event MakeEvent(IEventPayload payload) =>
        new(payload, SortableUniqueId.MinValue.Value, payload.GetType().Name, Guid.NewGuid(), new("", "", ""), []);

    public sealed record ReferencingEvent(bool IsDeletion) : IEventPayload, IReferencesExternalValues
    {
        public IEnumerable<ExternalValueRef> GetExternalValueRefs() => [Deleted, Retained];
    }

    public sealed record GoodProjector(string? Value = null, string? RetainedValue = null) : ICoreMultiProjectorWithExternalValues<GoodProjector>
    {
        public GoodProjector() : this(null, null) { }
        public static string MultiProjectorName => "deletion-good";
        public static string MultiProjectorVersion => "1";
        public static GoodProjector GenerateInitialPayload() => new();
        public static GoodProjector Project(GoodProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values)
        {
            var value = values.GetString(Deleted);
            return new(((ReferencingEvent)ev.Payload).IsDeletion ? null : value, values.GetString(Retained));
        }
    }
    public sealed record IndependentProjector : IMultiProjectorWithExternalValues<IndependentProjector>
    {
        public static string MultiProjectorName => "deletion-independent";
        public static string MultiProjectorVersion => "1";
        public static IndependentProjector GenerateInitialPayload() => new();
        public static IndependentProjector Project(IndependentProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values)
        {
            values.Get(Deleted);
            values.Get(Retained);
            return payload;
        }
    }
    public sealed record BadProjector(int EverPresent = 0) : ICoreMultiProjectorWithExternalValues<BadProjector>
    {
        public BadProjector() : this(0) { }
        public static string MultiProjectorName => "deletion-bad";
        public static string MultiProjectorVersion => "1";
        public static BadProjector GenerateInitialPayload() => new();
        public static BadProjector Project(BadProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values) =>
            new(payload.EverPresent + (values.Get(Deleted).IsPresent ? 1 : 0));
    }
    public sealed record UndeclaredProjector : ICoreMultiProjectorWithExternalValues<UndeclaredProjector>
    {
        public static string MultiProjectorName => "deletion-undeclared";
        public static string MultiProjectorVersion => "1";
        public static UndeclaredProjector GenerateInitialPayload() => new();
        public static UndeclaredProjector Project(UndeclaredProjector payload, Event ev, List<ITag> tags,
            DcbDomainTypes domain, SortableUniqueId threshold, IExternalValueAccessor values)
        {
            values.Get(new("values", "undeclared"));
            return payload;
        }
    }
}
[JsonSerializable(typeof(ExternalValueDeletionEquivalenceTests.GoodProjector))]
internal partial class DeletionJsonContext : JsonSerializerContext;
