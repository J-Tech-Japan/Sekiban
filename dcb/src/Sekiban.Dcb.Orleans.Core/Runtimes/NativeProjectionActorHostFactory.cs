using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Orleans.Grains;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Actors;

namespace Sekiban.Dcb.Runtime.Native;

/// <summary>
///     Native C# factory for creating NativeProjectionActorHost instances.
///     Captures DcbDomainTypes, IServiceProvider, and NativeMultiProjectionProjectionPrimitive
///     via DI constructor injection; the Grain never sees these dependencies.
/// </summary>
public class NativeProjectionActorHostFactory : IProjectionActorHostFactory
{
    private readonly DcbDomainTypes _domainTypes;
    private readonly IServiceProvider _serviceProvider;
    private readonly NativeMultiProjectionProjectionPrimitive _primitive;

    public NativeProjectionActorHostFactory(
        DcbDomainTypes domainTypes,
        IServiceProvider serviceProvider,
        NativeMultiProjectionProjectionPrimitive primitive)
    {
        _domainTypes = domainTypes;
        _serviceProvider = serviceProvider;
        _primitive = primitive;
    }

    public IProjectionActorHost Create(
        string projectorName,
        GeneralMultiProjectionActorOptions? options = null,
        ILogger? logger = null)
    {
        if (options?.ExternalValueProviders is null &&
            _domainTypes.MultiProjectorTypes is Domains.IExternalValueMultiProjectorTypes external &&
            external.UsesExternalValues(projectorName) &&
            _serviceProvider.GetService<IExternalValueProviderRegistry>() is { } registry)
        {
            options ??= new GeneralMultiProjectionActorOptions();
            options = MultiProjectionGrain.MergeActorOptions(options, new(
                options.PersistBatchSize, TimeSpan.FromSeconds(options.PersistIntervalSeconds),
                options.SkipPersistWhenSafeCheckpointUnchanged));
            options.ExternalValueProviders = registry;
        }
        return new NativeProjectionActorHost(
            _domainTypes,
            _serviceProvider,
            _primitive,
            projectorName,
            options,
            logger);
    }
}
