using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;
namespace Sekiban.Dcb.Domains;

public interface IExternalValueMultiProjectorTypes
{
    bool UsesExternalValues(string projectorName);
    IMultiProjectionPayload ProjectWithExternalValues(
        string projectorName, IMultiProjectionPayload payload, Event ev, List<ITag> tags,
        DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold, IExternalValueAccessor externalValues);
}
