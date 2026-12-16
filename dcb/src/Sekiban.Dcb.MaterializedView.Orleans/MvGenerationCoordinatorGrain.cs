using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Concurrency;
using Sekiban.Dcb.Orleans.ServiceId;

namespace Sekiban.Dcb.MaterializedView.Orleans;

[GenerateSerializer, Immutable]
public sealed record MvGenerationSwitchResult(
    [property: Id(0)] bool Succeeded,
    [property: Id(1)] int FailureReason,
    [property: Id(2)] string Message,
    [property: Id(3)] long? NewGeneration)
{
    internal static MvGenerationSwitchResult From(MvActivationResult result) =>
        new(result.Succeeded, (int)result.FailureReason, result.Message, result.NewGeneration);
}

[GenerateSerializer, Immutable]
public sealed record MvActiveGenerationStatus(
    [property: Id(0)] string ServiceId,
    [property: Id(1)] string ViewName,
    [property: Id(2)] int ActiveVersion,
    [property: Id(3)] long Generation,
    [property: Id(4)] int SwitchKind,
    [property: Id(5)] string? SwitchReason,
    [property: Id(6)] DateTimeOffset? SwitchedAtUtc);

public interface IMvVersionRetirementGrain : IGrainWithStringKey
{
    Task<MvRetirementResult> RetireAsync(int viewVersion, int expectedActiveVersion);
}

public interface IMvGenerationCoordinatorGrain : IGrainWithStringKey
{
    Task PrepareGenerationAsync(int viewVersion);
    Task<MvGenerationSwitchResult> SwitchAsync(int viewVersion);
    Task<MvGenerationSwitchResult> ForceReverseAsync(
        int retainedVersion,
        int expectedActiveVersion,
        long expectedActiveGeneration,
        string reason);

    [AlwaysInterleave]
    Task<MvActiveGenerationStatus?> GetActiveAsync();
}

public static class MvGenerationCoordinatorGrainKey
{
    private const string Prefix = "mv-coordinator::";

    public static string Build(string serviceId, string viewName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewName);
        return ServiceIdGrainKey.Build(serviceId, Prefix + viewName);
    }

    internal static (string ServiceId, string ViewName) Parse(string key)
    {
        var (serviceId, raw) = ServiceIdGrainKey.Parse(key);
        if (!raw.StartsWith(Prefix, StringComparison.Ordinal) || raw.Length == Prefix.Length)
        {
            throw new ArgumentException($"Invalid MV generation coordinator key '{key}'.", nameof(key));
        }

        return (serviceId, raw[Prefix.Length..]);
    }
}

/// <summary>Orleans single-flight facade over the same provider-neutral hosted coordinator.</summary>
public sealed class MvGenerationCoordinatorGrain(
    IMvGenerationCoordinator coordinator,
    IMvApplyHostFactory hostFactory) : Grain, IMvGenerationCoordinatorGrain, IMvVersionRetirementGrain
{
    private string _serviceId = string.Empty;
    private string _viewName = string.Empty;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        (_serviceId, _viewName) = MvGenerationCoordinatorGrainKey.Parse(this.GetPrimaryKeyString());
        return base.OnActivateAsync(cancellationToken);
    }

    public Task<MvRetirementResult> RetireAsync(int viewVersion, int expectedActiveVersion)
    {
        var options = ServiceProvider.GetRequiredService<IOptions<MvOptions>>().Value;
        if (UnsupportedMvRetirement.CheckMode(options, new(_serviceId, _viewName, viewVersion)) is { } refusal)
            return Task.FromResult(refusal);
        return coordinator is IMvVersionRetirement retirement
            ? retirement.RetireAsync(_viewName, viewVersion, expectedActiveVersion, _serviceId)
            : Task.FromResult(MvRetirementResult.From(MvRetirementOutcome.NotSupported));
    }

    public async Task PrepareGenerationAsync(int viewVersion)
    {
        var host = await CreateHostAsync(viewVersion);
        await coordinator.PrepareGenerationAsync(host, _serviceId);
        var worker = GrainFactory.GetGrain<IMaterializedViewGrain>(MvGrainKey.Build(_serviceId, _viewName, viewVersion));
        await worker.EnsureStartedAsync();
    }

    public async Task<MvGenerationSwitchResult> SwitchAsync(int viewVersion) =>
        MvGenerationSwitchResult.From(await coordinator.SwitchAsync(
                await CreateHostAsync(viewVersion),
                _serviceId,
                publisherKind: MvProjectionStatusPublisherKind.Orleans));

    public async Task<MvGenerationSwitchResult> ForceReverseAsync(
        int retainedVersion,
        int expectedActiveVersion,
        long expectedActiveGeneration,
        string reason) =>
        MvGenerationSwitchResult.From(await coordinator.ForceReverseAsync(
                await CreateHostAsync(retainedVersion),
                expectedActiveVersion,
                expectedActiveGeneration,
                reason,
                _serviceId,
                publisherKind: MvProjectionStatusPublisherKind.Orleans));

    public async Task<MvActiveGenerationStatus?> GetActiveAsync()
    {
        var active = await coordinator.GetActiveAsync(_viewName, _serviceId);
        return active is null
            ? null
            : new MvActiveGenerationStatus(
                active.ServiceId,
                active.ViewName,
                active.ActiveVersion,
                active.Generation,
                (int)active.SwitchKind,
                active.SwitchReason,
                active.SwitchedAtUtc);
    }

    private async Task<IMvApplyHost> CreateHostAsync(int version)
    {
        if (version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        var registry = ServiceProvider.GetRequiredService<IMvRegistryStore>();
        var options = ServiceProvider.GetRequiredService<IOptions<MvOptions>>().Value;
        var identity = new MvTransitionIdentity(_serviceId, _viewName, version);
        var capabilities = MvModeCapabilities.ResolveAndValidate(options, MvTransition.VerifyInitialization, identity);
        try
        {
            if (await MvQueryRead.IsRetiredAsync(registry, capabilities, identity, CancellationToken.None))
                throw new MvVersionRetiredException();
        }
        catch (System.Data.Common.DbException) when (capabilities.AllowsInfrastructureEnsure)
        {
            // First preparation can precede registry creation. The executor checks again under lock.
        }

        return hostFactory.Create(_viewName, version);
    }
}
