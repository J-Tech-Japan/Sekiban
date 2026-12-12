using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using Sekiban.Dcb.ExternalValues;
namespace Sekiban.Dcb.MultiProjections;

/// <summary>
/// Projects an event using its declared external values. The five-argument projection path is unsupported.
/// </summary>
public interface IMultiProjectorWithExternalValues<T> : IMultiProjector<T>, Sekiban.Dcb.ExternalValues.IExternalValueProjector
    where T : IMultiProjectorWithExternalValues<T>
{
    static abstract T Project(
        T payload,
        Event ev,
        List<ITag> tags,
        DcbDomainTypes domainTypes,
        SortableUniqueId safeWindowThreshold,
        IExternalValueAccessor externalValues);
    static T IMultiProjector<T>.Project(
        T payload,
        Event ev,
        List<ITag> tags,
        DcbDomainTypes domainTypes,
        SortableUniqueId safeWindowThreshold) =>
        throw new NotSupportedException("This projector projects only with external values.");
}
