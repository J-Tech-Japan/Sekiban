using Dcb.Domain;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ServiceId;

namespace Sekiban.Dcb.TestSupport;

internal sealed class SwitchingSerializer : IEventTypes, IServiceIdProvider
{
    private readonly IEventTypes _inner = DomainType.GetDomainTypes().EventTypes;
    public string Service { get; set; } = "original";
    public string GetCurrentServiceId() => Service;

    public string SerializeEventPayload(IEventPayload payload)
    {
        Service = "changed";
        if (payload is InvalidPayload) throw new System.Text.Json.JsonException();
        return _inner.SerializeEventPayload(payload);
    }

    public sealed record InvalidPayload : IEventPayload;
    public IEventPayload? DeserializeEventPayload(string name, string json) => _inner.DeserializeEventPayload(name, json);
    public Type? GetEventType(string name) => _inner.GetEventType(name);
}
