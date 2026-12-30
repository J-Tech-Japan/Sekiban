using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Sekiban.Dcb.Postgres;

internal static class PostgresEventStoreSchema
{
    /// <summary>
    ///     Creates the tables of the model when none of them exists and returns whether it did.
    ///     EnsureCreated alone does nothing as soon as the database has any table, for example
    ///     dcb_projection_statuses, which is created outside the model.
    /// </summary>
    internal static async Task<bool> EnsureCreatedAsync(
        SekibanDcbDbContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false)) return true;
            if (await HasTablesAsync(context, cancellationToken).ConfigureAwait(false)) return false;

            await context.GetService<IRelationalDatabaseCreator>()
                .CreateTablesAsync(cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateTable
                                               or PostgresErrorCodes.DuplicateObject
                                               or PostgresErrorCodes.UniqueViolation)
        {
            // Another host may have created the tables at the same time. EF Core creates them in one transaction,
            // so the host that loses leaves nothing behind.
            if (await HasTablesAsync(context, cancellationToken).ConfigureAwait(false)) return false;
            throw;
        }
    }

    // A migration history table means that migrations own the schema.
    private static Task<bool> HasTablesAsync(SekibanDcbDbContext context, CancellationToken cancellationToken)
    {
        string[] names =
        [
            .. context.Model.GetEntityTypes().Select(entity => entity.GetTableName()).OfType<string>(),
            HistoryRepository.DefaultTableName
        ];
        return context.Database
            .SqlQuery<bool>(
                $"""SELECT EXISTS (SELECT 1 FROM unnest({names}) AS name WHERE to_regclass(quote_ident(name)) IS NOT NULL) AS "Value" """)
            .SingleAsync(cancellationToken);
    }
}
