using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.MaterializedView.SqlServer;

public sealed class SqlServerMvExecutor : MvExecutorBase<SqlConnection>, IMvExecutor
{
    private readonly IEventStoreFactory? _eventStoreFactory;
    private readonly IEventStore? _legacyEventStore;
    private readonly IServiceIdProvider? _legacyServiceIdProvider;

    internal override bool SupportsVersionRetirement => true;

    internal override bool IsCommitRejected(Exception exception) =>
        exception is SqlException { Number: 1205 or 3930 or 3960 };

    protected override MvDbType DatabaseType => MvDbType.SqlServer;

    /// <summary>
    /// Creates the legacy single-service compatibility executor over an aggregate event store.
    /// Multi-service hosts should use the <see cref="IEventStoreFactory"/> constructor.
    /// </summary>
    public SqlServerMvExecutor(
        IEventStore eventStore,
        IServiceIdProvider serviceIdProvider,
        IMvRegistryStore registryStore,
        IOptions<MvOptions> options,
        ILogger<SqlServerMvExecutor> logger,
        string connectionString)
        : base(registryStore, options, logger, connectionString, serviceIdProvider)
    {
        (_legacyEventStore, _legacyServiceIdProvider) =
            RequireLegacyCompatibilityDependencies(eventStore, serviceIdProvider);
    }

    /// <summary>Creates an executor whose event reads use the standard service-scoped factory.</summary>
    public SqlServerMvExecutor(
        IEventStoreFactory eventStoreFactory,
        IMvRegistryStore registryStore,
        IOptions<MvOptions> options,
        ILogger<SqlServerMvExecutor> logger,
        string connectionString)
        : base(registryStore, options, logger, connectionString) =>
        _eventStoreFactory = RequireEventStoreFactory(eventStoreFactory);

    public override async Task<MvCatchUpResult> CatchUpOnceAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        var exactServiceId = ValidateServiceIdAtBoundary(serviceId);
        EnsureCatchUpIsAllowedAtBoundary(host, exactServiceId);
        return await CatchUpFromStoreAsync(
                host,
                exactServiceId,
                SelectEventStoreForService(exactServiceId),
                _eventStoreFactory is not null,
                cancellationToken)
            .ConfigureAwait(false);
    }

    protected override IEventStore SelectEventStoreForService(string exactServiceId) =>
        _eventStoreFactory is not null
            ? _eventStoreFactory.CreateForService(exactServiceId)
            : _legacyEventStore!;

    protected override async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    internal override async Task<IAsyncDisposable?> AcquireInitializationLockAsync(
        SqlConnection connection, IDbTransaction transaction, CancellationToken cancellationToken)
    {
        await SqlServerMvInitializationLock.AcquireAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        return null;
    }

    protected override IMvApplyQueryPort CreateQueryPort(
        SqlConnection connection,
        IDbTransaction transaction) =>
        new SqlServerMvApplyQueryPort(connection, transaction);

    protected override Task<int> ExecuteSqlAsync(
        SqlConnection connection,
        string sql,
        IReadOnlyList<MvParam> parameters,
        IDbTransaction transaction,
        CancellationToken cancellationToken) =>
        connection.ExecuteAsync(
            new CommandDefinition(
                sql,
                ToParameterDictionary(parameters),
                transaction,
                cancellationToken: cancellationToken));
}
