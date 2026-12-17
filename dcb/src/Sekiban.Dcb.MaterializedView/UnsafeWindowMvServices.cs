using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.MaterializedView;

internal sealed class WindowRegistrationMarker
{
    internal bool Duplicate { get; set; }
}

internal static class WindowServices<TProjector, TRow>
    where TProjector : class, IUnsafeWindowMvProjector<TRow>
    where TRow : class, new()
{
    internal static bool AlreadyRegistered(IServiceCollection services, string key)
    {
        var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(WindowRegistrationMarker) && Equals(d.ServiceKey, key));
        if (descriptor?.KeyedImplementationInstance is not WindowRegistrationMarker marker) return false;
        marker.Duplicate = true;
        return true;
    }

    internal delegate TWorker WorkerFactory<in TResolver, out TWorker>(TResolver resolver, TProjector projector,
        IEventStore store, IEventTypes types, string connection, ILogger logger, int batchSize,
        IExternalValueProviderRegistry? registry);

    internal static IServiceCollection Add<TResolver, TInitializer, TCatchUp, TPromoter, THost>(
        IServiceCollection services, string key, string connectionKey, string connection,
        int catchUpSize, int promotionSize, TimeSpan? idleDelay,
        Func<TProjector, TResolver> resolve,
        Func<TResolver, string, ILogger, TInitializer> initialize,
        WorkerFactory<TResolver, TCatchUp> catchUp, WorkerFactory<TResolver, TPromoter> promote,
        Func<TInitializer, TCatchUp, TPromoter, string, ILogger<THost>, TimeSpan?, THost> host)
        where TResolver : class where TInitializer : class where TCatchUp : class where TPromoter : class
        where THost : class, IHostedService
    {
        var marker = new WindowRegistrationMarker();
        services.AddKeyedSingleton(key, marker);
        services.TryAddSingleton<TProjector>();
        services.AddSingleton<IUnsafeWindowMvProjector<TRow>>(sp => sp.GetRequiredService<TProjector>());
        services.AddKeyedSingleton(connectionKey, connection);
        services.AddKeyedSingleton(key, (sp, _) => resolve(sp.GetRequiredService<TProjector>()));

        void Register<T>(Func<IServiceProvider, T> create) where T : class
        {
            services.AddKeyedSingleton(key, (sp, _) => create(sp));
            services.AddSingleton(sp => sp.GetRequiredKeyedService<T>(key));
        }

        void Worker<T>(WorkerFactory<TResolver, T> create, int size) where T : class =>
            Register(sp => create(sp.GetRequiredKeyedService<TResolver>(key), sp.GetRequiredService<TProjector>(),
                sp.GetRequiredService<IEventStore>(), sp.GetRequiredService<IEventTypes>(), connection,
                sp.GetRequiredService<ILogger<T>>(), size, sp.GetService<IExternalValueProviderRegistry>()));

        Register(sp => initialize(sp.GetRequiredKeyedService<TResolver>(key), connection,
            sp.GetRequiredService<ILogger<TInitializer>>()));
        Worker(catchUp, catchUpSize);
        Worker(promote, promotionSize);
        services.AddSingleton<IHostedService>(sp =>
        {
            var projector = sp.GetRequiredService<TProjector>();
            var logger = sp.GetRequiredService<ILogger<THost>>();
            if (marker.Duplicate)
                logger.LogWarning("Duplicate registration for unsafe window MV '{View}' ignored. Using the first registration.", projector.ViewName);
            if (projector is IUnsafeWindowMvExternalValueProjector<TRow> && sp.GetService<IExternalValueProviderRegistry>() is null)
                throw new InvalidOperationException($"Unsafe window MV '{projector.ViewName}' requires IExternalValueProviderRegistry.");
            return host(sp.GetRequiredKeyedService<TInitializer>(key), sp.GetRequiredKeyedService<TCatchUp>(key),
                sp.GetRequiredKeyedService<TPromoter>(key), projector.ViewName, logger, idleDelay);
        });
        return services;
    }
}
