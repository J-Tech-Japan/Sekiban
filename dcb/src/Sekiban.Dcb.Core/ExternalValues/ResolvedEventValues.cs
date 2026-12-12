using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
namespace Sekiban.Dcb.ExternalValues;

internal interface IExternalValueEventProcessor
{
    void ProcessEventWithValues(Event ev, SortableUniqueId threshold, DcbDomainTypes domain,
        IReadOnlyDictionary<ExternalValueRef, ExternalValue> values);
}

internal sealed class ResolvedEventValues(IReadOnlyDictionary<ExternalValueRef, ExternalValue> values)
    : IExternalValueAccessor
{
    public ExternalValue Get(ExternalValueRef reference) => values.TryGetValue(reference, out var value)
        ? value : throw new InvalidOperationException($"Event did not declare external value '{reference.ProviderName}/{reference.Id}'.");
}
