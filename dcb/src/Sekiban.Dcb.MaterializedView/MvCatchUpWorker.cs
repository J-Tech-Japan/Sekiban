using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.ServiceId;

namespace Sekiban.Dcb.MaterializedView;

public sealed class MvCatchUpWorker : BackgroundService
{
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failureCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MvProjectionStatusSnapshot> _publicationSnapshots = new(StringComparer.Ordinal);
    private readonly IMvExecutor _executor;
    private readonly IMvApplyHostFactory _hostFactory;
    private readonly ILogger<MvCatchUpWorker> _logger;
    private readonly List<MvApplyHostRegistration> _registrations;
    private readonly MvOptions _options;
    private readonly MvProjectionStatusPublisher? _statusPublisher;
    private readonly string _serviceId;

    public MvCatchUpWorker(
        IMvApplyHostFactory hostFactory,
        IMvExecutor executor,
        IOptions<MvOptions> options,
        ILogger<MvCatchUpWorker> logger)
        : this(hostFactory, executor, options, logger, serviceId: null, statusPublisher: null)
    {
    }

    /// <summary>
    /// Creates one immutable worker bound to one exact service identity.
    /// </summary>
    public MvCatchUpWorker(
        IMvApplyHostFactory hostFactory,
        IMvExecutor executor,
        IOptions<MvOptions> options,
        ILogger<MvCatchUpWorker> logger,
        string? serviceId)
        : this(hostFactory, executor, options, logger, serviceId, statusPublisher: null)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public MvCatchUpWorker(
        IMvApplyHostFactory hostFactory,
        IMvExecutor executor,
        IOptions<MvOptions> options,
        ILogger<MvCatchUpWorker> logger,
        MvProjectionStatusPublisher statusPublisher)
        : this(hostFactory, executor, options, logger, serviceId: null, statusPublisher)
    {
    }

    public MvCatchUpWorker(
        IMvApplyHostFactory hostFactory,
        IMvExecutor executor,
        IOptions<MvOptions> options,
        ILogger<MvCatchUpWorker> logger,
        string? serviceId,
        MvProjectionStatusPublisher? statusPublisher)
    {
        _executor = executor;
        _hostFactory = hostFactory;
        _logger = logger;
        _registrations = [.. hostFactory.GetRegistrations()];
        _options = options.Value;
        _serviceId = ResolveWorkerServiceId(serviceId, _options);
        _statusPublisher = statusPublisher;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await InitializeProjectorsAsync(stoppingToken).ConfigureAwait(false);

        var capabilities = MvModeCapabilities.ResolveAndValidate(
            _options,
            MvTransition.CatchUp,
            MvTransitionIdentity.Unknown);
        if (!capabilities.AllowsProjectorApply || !capabilities.AllowsLifecycleDml)
        {
            _logger.LogInformation("Materialized-view worker verified the pre-provisioned contract and will not run a mutating catch-up lifecycle.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var cycle = await RunCatchUpCycleAsync(stoppingToken).ConfigureAwait(false);
            if (cycle.ShouldStop)
            {
                return;
            }

            if (cycle.AppliedEvents == 0 || cycle.ShouldDelay)
            {
                await Task.Delay(_options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task InitializeProjectorsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var registration in _registrations.ToArray())
                {
                    try
                    {
                        var host = _hostFactory.Create(registration.ViewName, registration.ViewVersion);
                        await _executor.InitializeAsync(host, _serviceId, stoppingToken).ConfigureAwait(false);
                        _publicationSnapshots[GetProjectorKey(registration)] =
                            MvProjectionStatusSnapshot.Unknown(MvStatus.CatchingUp);
                    }
                    catch (MvVersionRetiredException)
                    {
                        RemoveRetired(registration);
                    }
                }

                return;
            }
            catch (MvInitializationException ex) when (
                MvModeCapabilities.ResolveAndValidate(
                        _options,
                        MvTransition.Initialize,
                        MvTransitionIdentity.Unknown)
                    .RequiresVerification &&
                !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Verification-mode materialized-view startup is gated until the pre-provisioned schema is compatible; retrying after {RetryDelay}.",
                    GetVerificationRetryDelay());
                foreach (var registration in _registrations.ToArray())
                {
                    var snapshot = MvProjectionStatusSnapshot.Unknown(MvStatus.Faulted);
                    _publicationSnapshots[GetProjectorKey(registration)] = snapshot;
                    if (_statusPublisher is not null)
                    {
                        try
                        {
                            await _statusPublisher.PublishIfDueAsync(
                                    _serviceId,
                                    registration.ViewName,
                                    registration.ViewVersion,
                                    snapshot,
                                    MvProjectionStatusPublisherKind.HostedWorker,
                                    stoppingToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception statusException) when (statusException is not OperationCanceledException)
                        {
                            _logger.LogWarning(
                                statusException,
                                "Unable to publish verify-only startup health for {ViewName}/{ViewVersion}.",
                                registration.ViewName,
                                registration.ViewVersion);
                        }
                    }
                }

                await Task.Delay(GetVerificationRetryDelay(), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private void RemoveRetired(MvApplyHostRegistration registration)
    {
        _registrations.Remove(registration);
        var key = GetProjectorKey(registration);
        _failureCounts.Remove(key);
        _publicationSnapshots.Remove(key);
        _retries.Remove(key);
        _logger.LogInformation("Stopped retired materialized view {ViewName}/{ViewVersion}.",
            registration.ViewName, registration.ViewVersion);
    }

    private TimeSpan GetVerificationRetryDelay() =>
        _options.VerifyOnlyRetryDelay > TimeSpan.Zero
            ? _options.VerifyOnlyRetryDelay
            : _options.PollInterval > TimeSpan.Zero
                ? _options.PollInterval
                : TimeSpan.FromSeconds(1);

    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    private readonly Dictionary<string, MvExternalRetry> _retries = new(StringComparer.Ordinal);

    internal async Task<CatchUpCycleResult> RunCatchUpCycleAsync(CancellationToken stoppingToken)
    {
        var appliedEvents = 0;
        var shouldDelay = false;
        var lastSnapshot = MvProjectionStatusSnapshot.Unknown(MvStatus.CatchingUp);

        foreach (var registration in _registrations.ToArray())
        {
            var projectorResult = await ProcessProjectorAsync(registration, stoppingToken).ConfigureAwait(false);
            lastSnapshot = projectorResult.ProjectionStatus;
            if (_statusPublisher is not null)
            {
                await _statusPublisher.PublishIfDueAsync(
                        _serviceId,
                        registration.ViewName,
                        registration.ViewVersion,
                        projectorResult.ProjectionStatus,
                        MvProjectionStatusPublisherKind.HostedWorker,
                        stoppingToken)
                    .ConfigureAwait(false);
            }

            if (projectorResult.ProjectionStatus.Status == MvStatus.Retired)
            {
                RemoveRetired(registration);
                continue;
            }
            if (projectorResult.ShouldStop)
            {
                var key = GetProjectorKey(registration);
                _stopped.Add(key);
                _failureCounts.Remove(key);
            }

            appliedEvents += projectorResult.AppliedEvents;
            shouldDelay |= projectorResult.ShouldDelay;
        }

        var shouldStop = _stopped.Count > 0 && _stopped.Count == _registrations.Count;
        return new CatchUpCycleResult(appliedEvents, shouldDelay, shouldStop, lastSnapshot);
    }

    private async Task<CatchUpCycleResult> ProcessProjectorAsync(
        MvApplyHostRegistration registration,
        CancellationToken stoppingToken)
    {
        var key = GetProjectorKey(registration);
        if (_stopped.Contains(key))
            return new CatchUpCycleResult(0, false, false, GetSnapshot(registration));
        if (_retries.TryGetValue(key, out var retry) && UtcNow() < retry.RetryAt)
            return new CatchUpCycleResult(0, false, false, GetSnapshot(registration));

        CatchUpCycleResult Unavailable(string message)
        {
            retry ??= new MvExternalRetry();
            retry.Schedule(UtcNow());
            _retries[key] = retry;
            _logger.LogWarning("{Unavailable}", message);
            return new CatchUpCycleResult(0, false, false, GetSnapshot(registration));
        }

        var host = _hostFactory.Create(registration.ViewName, registration.ViewVersion);
        try
        {
            var result = await _executor.CatchUpOnceAsync(host, _serviceId, stoppingToken).ConfigureAwait(false);
            if (result.Outcome == MvCatchUpOutcome.Retired)
                return new CatchUpCycleResult(0, false, false, MvProjectionStatusSnapshot.Unknown(MvStatus.Retired));
            if (result.Outcome == MvCatchUpOutcome.ExternalValueUnavailable)
                return Unavailable(result.ErrorMessage ?? "External value provider unavailable.");

            _retries.Remove(key);
            if (result.IsFailure)
            {
                throw new InvalidOperationException(result.ErrorMessage);
            }
            _failureCounts.Remove(key);
            var snapshot = result.ProjectionStatus ?? GetSnapshot(registration);
            _publicationSnapshots[key] = snapshot;
            return new CatchUpCycleResult(result.AppliedEvents, result.ReachedUnsafeWindow || result.Outcome == MvCatchUpOutcome.Superseded, ShouldStop: false, snapshot);
        }
        catch (MvVersionRetiredException)
        {
            return new CatchUpCycleResult(0, false, false, MvProjectionStatusSnapshot.Unknown(MvStatus.Retired));
        }
        catch (Exception ex) when (MvExternalRetry.UnavailableMessage(ex) is { } message)
        {
            return Unavailable(message);
        }
        catch (NotSupportedException ex)
        {
            _retries.Remove(key);
            _logger.LogError(
                ex,
                "Stopped materialized view {ViewName}/{ViewVersion} because catch-up encountered an unsupported operation.",
                registration.ViewName,
                registration.ViewVersion);
            var snapshot = GetSnapshot(registration) with { Status = MvStatus.Faulted };
            _publicationSnapshots[key] = snapshot;
            return new CatchUpCycleResult(0, ShouldDelay: false, ShouldStop: true, snapshot);
        }
        catch (Exception ex)
        {
            _retries.Remove(key);
            var failures = IncrementFailureCount(registration);
            if (failures >= _options.MaxConsecutiveFailuresBeforeStop)
            {
                _logger.LogError(
                    ex,
                    "Halted materialized view {ViewName}/{ViewVersion} after {FailureCount} consecutive failures.",
                    registration.ViewName,
                    registration.ViewVersion,
                    failures);
                var halted = GetSnapshot(registration) with { Status = MvStatus.Faulted };
                _publicationSnapshots[key] = halted;
                return new CatchUpCycleResult(0, ShouldDelay: false, ShouldStop: true, halted);
            }

            _logger.LogWarning(
                ex,
                "Materialized view worker retrying {ViewName}/{ViewVersion} after failure {FailureCount}/{MaxFailures}.",
                registration.ViewName,
                registration.ViewVersion,
                failures,
                _options.MaxConsecutiveFailuresBeforeStop);
            var retrying = GetSnapshot(registration) with { Status = MvStatus.Faulted };
            _publicationSnapshots[key] = retrying;
            return new CatchUpCycleResult(0, ShouldDelay: true, ShouldStop: false, retrying);
        }
    }

    private MvProjectionStatusSnapshot GetSnapshot(MvApplyHostRegistration registration) =>
        _publicationSnapshots.TryGetValue(GetProjectorKey(registration), out var snapshot)
            ? snapshot
            : MvProjectionStatusSnapshot.Unknown(MvStatus.CatchingUp);

    private int IncrementFailureCount(MvApplyHostRegistration registration)
    {
        var key = GetProjectorKey(registration);
        var failures = _failureCounts.TryGetValue(key, out var currentFailures) ? currentFailures + 1 : 1;
        _failureCounts[key] = failures;
        return failures;
    }

    private static string GetProjectorKey(MvApplyHostRegistration registration) =>
        $"{registration.ViewName}:{registration.ViewVersion}";

    private static string ResolveWorkerServiceId(string? serviceId, MvOptions options)
    {
        var requested = string.IsNullOrWhiteSpace(serviceId) ? options.ServiceId : serviceId;
        if (string.IsNullOrWhiteSpace(requested))
        {
            throw new InvalidOperationException(
                "MvCatchUpWorker requires an exact ServiceId. Configure MvOptions.ServiceId or register a service-bound worker.");
        }

        var normalized = ServiceIdValidator.NormalizeAndValidate(requested);
        if (!string.IsNullOrWhiteSpace(serviceId) && !string.IsNullOrWhiteSpace(options.ServiceId))
        {
            var configured = ServiceIdValidator.NormalizeAndValidate(options.ServiceId);
            if (!string.Equals(configured, normalized, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"MvCatchUpWorker requested ServiceId '{normalized}', but MvOptions is bound to '{configured}'.");
            }
        }

        if (string.Equals(normalized, DefaultServiceIdProvider.DefaultServiceId, StringComparison.Ordinal) &&
            !options.AllowDefaultServiceId)
        {
            throw new InvalidOperationException(
                "MvCatchUpWorker cannot use the implicit default ServiceId. Set AllowDefaultServiceId only for an explicit single-service compatibility registration.");
        }

        return normalized;
    }

    internal sealed record CatchUpCycleResult(
        int AppliedEvents,
        bool ShouldDelay,
        bool ShouldStop,
        MvProjectionStatusSnapshot ProjectionStatus);
}
