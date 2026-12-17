using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sekiban.Dcb.MaterializedView.Sqlite;

public static class UnsafeWindowMvSqliteRegistration
{
    public static string ConnectionStringKey<TProjector>() =>
        "UnsafeWindowMvSqlite:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    public static string SchemaResolverKey<TProjector>() =>
        "UnsafeWindowMvSqliteResolver:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    public static IServiceCollection AddSekibanDcbUnsafeWindowMvSqlite<TProjector, TRow>(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionStringName = "DcbMaterializedViewSqlite",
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
                $"Connection string '{connectionStringName}' not found — unsafe window MV (SQLite) requires a SQLite connection string.");

        return services.AddSekibanDcbUnsafeWindowMvSqlite<TProjector, TRow>(
            connectionString,
            idleDelay,
            catchUpBatchSize,
            promotionBatchSize);
    }

    public static IServiceCollection AddSekibanDcbUnsafeWindowMvSqlite<TProjector, TRow>(
        this IServiceCollection services,
        string connectionString,
        TimeSpan? idleDelay = null,
        int catchUpBatchSize = 256,
        int promotionBatchSize = 32)
        where TProjector : class, IUnsafeWindowMvProjector<TRow>
        where TRow : class, new()
    {
        if (WindowServices<TProjector, TRow>.AlreadyRegistered(services, SchemaResolverKey<TProjector>())) return services;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must be non-empty.", nameof(connectionString));
        }

        return WindowServices<TProjector, TRow>.Add<
            UnsafeWindowMvSqliteSchemaResolver, UnsafeWindowMvSqliteInitializer,
            UnsafeWindowMvSqliteCatchUpWorker<TRow>, UnsafeWindowMvSqlitePromoter<TRow>, UnsafeWindowMvHostedService>(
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
