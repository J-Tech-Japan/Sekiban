using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;

namespace SekibanDcbDeciderAws.ApiService.Views;

/// <summary>
///     Readiness: the application can answer lists once every view has been built for the first time.
/// </summary>
public sealed class ViewsHealthCheck(IMvOrleansQueryAccessor accessor, IEnumerable<IMaterializedViewProjector> projectors) : IHealthCheck
{
    private volatile bool _ready;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_ready)
        {
            return HealthCheckResult.Healthy();
        }

        foreach (var projector in projectors)
        {
            try
            {
                await accessor.GetAsync(projector, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return HealthCheckResult.Unhealthy($"The view {projector.ViewName} is not ready", ex);
            }
        }

        _ready = true;
        return HealthCheckResult.Healthy();
    }
}
