using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sekiban.Dcb.MaterializedView.Postgres;

public static class UnsafeWindowMvRegistration
{
    /// <summary>
    ///     Returns the keyed-singleton lookup name sample / test code can use
    ///     to resolve the Postgres connection string that the runtime wired
    ///     for the projector <typeparamref name="TProjector" />. Keyed by the
    ///     projector type so multiple projectors (including v1/v2 side-by-side
    ///     or projectors that share a common row DTO) register without
    ///     colliding.
    /// </summary>
    public static string ConnectionStringKey<TProjector>() =>
        "UnsafeWindowMv:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    /// <summary>
    ///     Returns the keyed-singleton lookup name sample / test code can use
    ///     to resolve the <see cref="UnsafeWindowMvSchemaResolver" /> wired
    ///     for the projector <typeparamref name="TProjector" />. Using the
    ///     projector type as the key avoids collisions when several views
    ///     share a single row DTO.
    /// </summary>
    public static string SchemaResolverKey<TProjector>() =>
        "UnsafeWindowMvResolver:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    /// <summary>
    ///     Registers an unsafe-window materialized view projector and all the
    ///     supporting runtime pieces (initializer, catch-up worker, promoter,
    ///     hosted service). Pulls the Postgres connection string from
    ///     <paramref name="configuration" /> using <paramref name="connectionStringName" />.
    /// </summary>
    public static IServiceCollection AddSekibanDcbUnsafeWindowMv<TProjector, TRow>(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionStringName = "DcbMaterializedViewPostgres",
        TimeSpan? idleDelay = null,
        int catchUpBatchSize = 256,
        int promotionBatchSize = 32)
        where TProjector : class, IUnsafeWindowMvProjector<TRow>
        where TRow : class, new()
    {
        if (WindowServices<TProjector, TRow>.AlreadyRegistered(services, SchemaResolverKey<TProjector>())) return services;
        if (string.IsNullOrWhiteSpace(connectionStringName))
        {
            throw new ArgumentException("Connection string name must be non-empty.", nameof(connectionStringName));
        }

        var connectionString = configuration.GetConnectionString(connectionStringName)
            ?? configuration[$"ConnectionStrings:{connectionStringName}"]
            ?? throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' not found — unsafe window MV requires a Postgres database.");

        return WindowServices<TProjector, TRow>.Add<
            UnsafeWindowMvSchemaResolver, UnsafeWindowMvInitializer,
            UnsafeWindowMvCatchUpWorker<TRow>, UnsafeWindowMvPromoter<TRow>, UnsafeWindowMvHostedService<TRow>>(
            services, SchemaResolverKey<TProjector>(), ConnectionStringKey<TProjector>(), connectionString,
            catchUpBatchSize, promotionBatchSize, idleDelay,
            p => new(p.ViewName, p.ViewVersion, p.Schema),
            (r, cs, log) => new(r, cs, log),
            (r, p, store, types, cs, log, size, registry) =>
                new(r, p, store, types, cs, log, size, registry),
            (r, p, store, types, cs, log, size, registry) =>
                new(r, p, store, types, cs, log, size, registry),
            (init, worker, promoter, view, log, delay) =>
                new(init, worker, promoter, view, log, delay));
    }
}
