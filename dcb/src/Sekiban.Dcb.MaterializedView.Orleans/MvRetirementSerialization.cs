namespace Sekiban.Dcb.MaterializedView.Orleans;

// Keep the core lifecycle contracts independent of Orleans while preserving typed refusals remotely.
[GenerateSerializer]
internal record struct TransitionRefusalSurrogate(
    [property: Id(0)] int Mode,
    [property: Id(1)] int Transition,
    [property: Id(2)] int Reason,
    [property: Id(3)] string ServiceId,
    [property: Id(4)] string ViewName,
    [property: Id(5)] int ViewVersion)
{
    internal readonly MvTransitionIdentity Identity => new(ServiceId, ViewName, ViewVersion);

    internal static TransitionRefusalSurrogate From(MvTransitionNotAllowedException value) =>
        new((int)value.Mode, (int)value.Transition, (int)value.Reason, value.ServiceId, value.ViewName, value.ViewVersion);
}

[RegisterConverter]
internal sealed class TransitionRefusalConverter : IConverter<MvTransitionNotAllowedException, TransitionRefusalSurrogate>
{
    public MvTransitionNotAllowedException ConvertFromSurrogate(in TransitionRefusalSurrogate value) =>
        new((MvInitializationMode)value.Mode, (MvTransition)value.Transition,
            (MvTransitionNotAllowedReason)value.Reason, value.Identity);

    public TransitionRefusalSurrogate ConvertToSurrogate(in MvTransitionNotAllowedException value) =>
        TransitionRefusalSurrogate.From(value);
}

[RegisterConverter]
internal sealed class VerifiedConfigurationConverter : IConverter<MvVerifiedExecutionConfigurationException, TransitionRefusalSurrogate>
{
    public MvVerifiedExecutionConfigurationException ConvertFromSurrogate(in TransitionRefusalSurrogate value) =>
        new((MvInitializationMode)value.Mode, (MvTransition)value.Transition, value.Identity);

    public TransitionRefusalSurrogate ConvertToSurrogate(in MvVerifiedExecutionConfigurationException value) =>
        TransitionRefusalSurrogate.From(value);
}

[GenerateSerializer]
internal struct RetiredSurrogate;

[RegisterConverter]
internal sealed class RetiredConverter : IConverter<MvVersionRetiredException, RetiredSurrogate>
{
    public MvVersionRetiredException ConvertFromSurrogate(in RetiredSurrogate value) => new();
    public RetiredSurrogate ConvertToSurrogate(in MvVersionRetiredException value) => default;
}

[GenerateSerializer]
internal record struct RetirementSurrogate([property: Id(0)] int Outcome, [property: Id(1)] string Message);

[RegisterConverter]
internal sealed class RetirementConverter : IConverter<MvRetirementResult, RetirementSurrogate>
{
    public MvRetirementResult ConvertFromSurrogate(in RetirementSurrogate value) =>
        new((MvRetirementOutcome)value.Outcome, value.Message);

    public RetirementSurrogate ConvertToSurrogate(in MvRetirementResult value) =>
        new((int)value.Outcome, value.Message);
}
