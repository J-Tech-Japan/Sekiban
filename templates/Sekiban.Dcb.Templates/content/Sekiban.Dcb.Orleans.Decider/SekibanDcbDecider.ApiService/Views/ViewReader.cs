using System.Data.Common;
//#if (sqlserver)
using Microsoft.Data.SqlClient;
//#else
using Npgsql;
//#endif
using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;

namespace SekibanDcbDecider.ApiService.Views;

/// <summary>Opens a materialized view for reading.</summary>
public sealed class ViewReader(IMvOrleansQueryAccessor accessor)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <param name="projector">The view to read.</param>
    /// <param name="waitForSortableUniqueId">
    ///     The <c>sortableUniqueId</c> of a command. The method returns when the view contains its events.
    /// </param>
    /// <param name="cancellationToken">Stops the waiting.</param>
    public async Task<OpenView> OpenAsync(
        IMaterializedViewProjector projector,
        string? waitForSortableUniqueId,
        CancellationToken cancellationToken)
    {
        var context = await accessor.GetAsync(projector, cancellationToken: cancellationToken);
        if (!string.IsNullOrWhiteSpace(waitForSortableUniqueId))
        {
            await WaitAsync(context, waitForSortableUniqueId, cancellationToken);
        }

        //#if (sqlserver)
        var connection = new SqlConnection(context.ConnectionString);
        //#else
        var connection = new NpgsqlConnection(context.ConnectionString);
        //#endif
        await connection.OpenAsync(cancellationToken);
        return new OpenView(connection, name => context.GetRequiredTable(name).PhysicalTable);
    }

    private static async Task WaitAsync(MvOrleansQueryContext context, string sortableUniqueId, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + MaxWait;
        while (!await context.Grain.IsSortableUniqueIdReceived(sortableUniqueId))
        {
            if (DateTime.UtcNow >= until)
            {
                throw new ViewNotUpToDateException(context.Entries[0].ViewName);
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }
}

/// <summary>An open connection, and the physical name of each logical table of the view.</summary>
public sealed record OpenView(DbConnection Connection, Func<string, string> Table) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

/// <summary>The command succeeded, but the view does not contain its events yet. The API answers 504.</summary>
public sealed class ViewNotUpToDateException(string viewName)
    : Exception($"The view {viewName} does not contain the change yet. Try again.");
