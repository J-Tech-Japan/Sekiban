using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sekiban.Dcb.MaterializedView.SqlServer;

public static class UnsafeWindowMvSqlServerRegistration
{
    public static string ConnectionStringKey<TProjector>() =>
        "UnsafeWindowMvSqlServer:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    public static string SchemaResolverKey<TProjector>() =>
        "UnsafeWindowMvSqlServerResolver:" + (typeof(TProjector).FullName ?? typeof(TProjector).Name);

    public static IServiceCollection AddSekibanDcbUnsafeWindowMvSqlServer<TProjector, TRow>(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionStringName = "DcbMaterializedViewSqlServer",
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
                $"Connection string '{connectionStringName}' not found — unsafe window MV (SQL Server) requires a SQL Server database.");

        return services.AddSekibanDcbUnsafeWindowMvSqlServer<TProjector, TRow>(
            connectionString,
            idleDelay,
            catchUpBatchSize,
            promotionBatchSize);
    }

    public static IServiceCollection AddSekibanDcbUnsafeWindowMvSqlServer<TProjector, TRow>(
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
            UnsafeWindowMvSqlServerSchemaResolver, UnsafeWindowMvSqlServerInitializer,
            UnsafeWindowMvSqlServerCatchUpWorker<TRow>, UnsafeWindowMvSqlServerPromoter<TRow>, UnsafeWindowMvHostedService>(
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
