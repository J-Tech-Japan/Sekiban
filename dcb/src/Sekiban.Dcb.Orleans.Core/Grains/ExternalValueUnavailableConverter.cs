using Sekiban.Dcb.ExternalValues;

namespace Sekiban.Dcb.Orleans.Grains;

[GenerateSerializer]
internal struct ExternalValueUnavailableSurrogate
{
    [Id(0)] public string ProviderName { get; set; }
    [Id(1)] public string Id { get; set; }
    [Id(2)] public string Reason { get; set; }
}

// Provider exceptions may themselves have no Orleans codec.
[RegisterConverter]
internal sealed class ExternalValueUnavailableConverter
    : IConverter<ExternalValueUnavailableException, ExternalValueUnavailableSurrogate>
{
    public ExternalValueUnavailableException ConvertFromSurrogate(in ExternalValueUnavailableSurrogate value) =>
        new(new(value.ProviderName, value.Id), new InvalidOperationException(value.Reason));

    public ExternalValueUnavailableSurrogate ConvertToSurrogate(in ExternalValueUnavailableException value) =>
        new() { ProviderName = value.Reference.ProviderName, Id = value.Reference.Id, Reason = value.InnerException?.Message ?? value.Message };
}
