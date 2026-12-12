using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Tags;
namespace Sekiban.Dcb.Testing;

/// <summary>
/// Compares replay before deletion with replay after crypto shredding. On side B the deletion event's
/// own declared refs resolve as on side A, except the deleted refs, which resolve to Absent.
/// Both sides reject access to undeclared refs and reject missing values as Unavailable.
/// </summary>
public static class ExternalValueDeletionEquivalence
{
    public static void AssertEquivalent<T>(
        IReadOnlyList<Event> events, Event deletionEvent, IReadOnlyCollection<ExternalValueRef> deletedRefs,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values, DcbDomainTypes domainTypes,
        JsonTypeInfo<T> typeInfo) where T : ICoreMultiProjectorWithExternalValues<T> =>
        AssertEquivalent(events, deletionEvent, deletedRefs, values, domainTypes, T.GenerateInitialPayload,
            T.Project, payload => JsonSerializer.Serialize(payload, typeInfo));

    public static void AssertEquivalent<T>(
        IReadOnlyList<Event> events, Event deletionEvent, IReadOnlyCollection<ExternalValueRef> deletedRefs,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values, DcbDomainTypes domainTypes,
        JsonSerializerOptions? options = null) where T : ICoreMultiProjectorWithExternalValues<T> =>
        AssertEquivalent(events, deletionEvent, deletedRefs, values, domainTypes, T.GenerateInitialPayload,
            T.Project, payload => JsonSerializer.Serialize(payload, options));

    /// <summary>Adapter for projectors in the independent WithoutResult lineage.</summary>
    public static void AssertEquivalent<T>(
        IReadOnlyList<Event> events, Event deletionEvent, IReadOnlyCollection<ExternalValueRef> deletedRefs,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values, DcbDomainTypes domainTypes,
        Func<T> generateInitialPayload,
        Func<T, Event, List<ITag>, DcbDomainTypes, SortableUniqueId, IExternalValueAccessor, T> project,
        JsonTypeInfo<T> typeInfo) =>
        AssertEquivalent(events, deletionEvent, deletedRefs, values, domainTypes, generateInitialPayload,
            project, payload => JsonSerializer.Serialize(payload, typeInfo));

    /// <summary>Adapter for projectors in the independent WithoutResult lineage.</summary>
    public static void AssertEquivalent<T>(
        IReadOnlyList<Event> events, Event deletionEvent, IReadOnlyCollection<ExternalValueRef> deletedRefs,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values, DcbDomainTypes domainTypes,
        Func<T> generateInitialPayload,
        Func<T, Event, List<ITag>, DcbDomainTypes, SortableUniqueId, IExternalValueAccessor, T> project,
        JsonSerializerOptions? options = null) =>
        AssertEquivalent(events, deletionEvent, deletedRefs, values, domainTypes, generateInitialPayload,
            project, payload => JsonSerializer.Serialize(payload, options));

    private static void AssertEquivalent<T>(
        IReadOnlyList<Event> events, Event deletionEvent, IReadOnlyCollection<ExternalValueRef> deletedRefs,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values, DcbDomainTypes domainTypes,
        Func<T> generateInitialPayload,
        Func<T, Event, List<ITag>, DcbDomainTypes, SortableUniqueId, IExternalValueAccessor, T> project,
        Func<T, string> serialize)
    {
        var deleted = deletedRefs.ToHashSet();
        T Replay(bool shredded)
        {
            var state = generateInitialPayload();
            foreach (var ev in events.Append(deletionEvent))
            {
                var declared = (ev.Payload as IReferencesExternalValues)?.GetExternalValueRefs().ToHashSet() ?? [];
                var accessor = new Accessor(declared, shredded ? deleted : [], values);
                var tags = ev.Tags.Select(domainTypes.TagTypes.GetTag).ToList();
                state = project(state, ev, tags, domainTypes, SortableUniqueId.MinValue, accessor);
            }
            return state;
        }
        var a = OperationFingerprint.CanonicalizeJson(serialize(Replay(false)));
        var b = OperationFingerprint.CanonicalizeJson(serialize(Replay(true)));
        if (!a.AsSpan().SequenceEqual(b))
            throw new InvalidOperationException($"External value deletion equivalence failed.\nA: {Encoding.UTF8.GetString(a)}\nB: {Encoding.UTF8.GetString(b)}");
    }

    private sealed class Accessor(
        HashSet<ExternalValueRef> declared, HashSet<ExternalValueRef> deleted,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values) : IExternalValueAccessor
    {
        public ExternalValue Get(ExternalValueRef reference)
        {
            if (!declared.Contains(reference))
                throw new InvalidOperationException($"Event did not declare external value '{reference}'.");
            if (deleted.Contains(reference)) return ExternalValue.Absent;
            return values.TryGetValue(reference, out var value) ? value :
                throw new ExternalValueUnavailableException(reference, new KeyNotFoundException("No test value supplied."));
        }
    }
}
