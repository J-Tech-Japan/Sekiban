using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Storage;
using static Sekiban.Dcb.MaterializedView.UnsafeWindowMvReservedColumns;

namespace Sekiban.Dcb.MaterializedView;

internal static class WindowOrder
{
    internal static bool Ignore(string position, string? tombstone) =>
        string.CompareOrdinal(position, tombstone) <= 0;

    internal static string? LowerBound(string? tombstone, string? safe, bool rebuild) =>
        rebuild || string.CompareOrdinal(tombstone, safe) >= 0 ? tombstone : safe;
}

internal sealed class WindowProcessor<TRow, TConnection>(
    WindowTables tables, IUnsafeWindowMvProjector<TRow> projector, IExternalValueProviderRegistry? registry = null)
    where TRow : class, new()
    where TConnection : DbConnection
{
    private readonly IUnsafeWindowMvExternalValueProjector<TRow>? _external =
        projector as IUnsafeWindowMvExternalValueProjector<TRow>;

    private static string? Position(Dictionary<string, object>? row) => (string?)row?[LastSortableUniqueId];
    private static long Version(Dictionary<string, object>? row) => Convert.ToInt64(row?[LastEventVersion]);
    private TRow? Hydrate(Dictionary<string, object>? row) =>
        row is null ? null : UnsafeWindowMvRowHydrator<TRow>.Hydrate(projector.Schema, row);

    internal UnsafeWindowMvApplyOutcome Apply(string key, TRow? current, Event ev, IExternalValueAccessor values)
    {
        var outcome = _external is null ? projector.Apply(current, ev) : _external.Apply(current, ev, values);
        if (_external is not null && outcome is UnsafeWindowMvApplyOutcome.Delete)
            throw new InvalidOperationException("Delete retains business columns. Use Erase for external-value views.");
        var actual = outcome switch
        {
            UnsafeWindowMvApplyOutcome.Upsert up => up.ProjectionKey,
            UnsafeWindowMvApplyOutcome.Delete del => del.ProjectionKey,
            UnsafeWindowMvApplyOutcome.Erase erase => erase.ProjectionKey,
            _ => key
        };
        if (!string.Equals(actual, key, StringComparison.Ordinal))
            throw new InvalidOperationException($"Projector '{projector.ViewName}' returned a different projection key from Apply than GetProjectionKey.");
        return outcome;
    }

    internal async Task StreamAsync(TConnection connection, IDbTransaction tx, Event ev, IExternalValueAccessor? values, CancellationToken ct,
        Func<TConnection, IDbTransaction, string, IDictionary<string, object>, CancellationToken, Task> mirror,
        Func<TConnection, IDbTransaction, string, object, bool, Event, long, CancellationToken, Task> upsert,
        Func<TConnection, IDbTransaction, string, TRow?, IDictionary<string, object>?, Event, long, CancellationToken, Task> delete)
    {
        if (_external is not null && values is null)
            throw new InvalidOperationException("Use the catch-up worker to prefetch external values.");
        var key = projector.GetProjectionKey(ev);
        if (key is null) return;
        var db = new WindowSession(tables, connection, tx, ct);
        var state = (await db.LockAsync(key, false).ConfigureAwait(false))!;
        var position = ev.SortableUniqueIdValue;
        if (WindowOrder.Ignore(position, Position(state.Tombstone))) return;

        // A legacy writer may have recreated rows behind the erase boundary.
        if (Position(state.Tombstone) is { } boundary)
        {
            if (state.Pending is not null && string.CompareOrdinal(Position(state.Pending), boundary) <= 0)
            {
                await db.DeleteAsync(tables.Pending, key).ConfigureAwait(false);
                state = state with { Pending = null, Safe = await db.ReadAsync(tables.Safe, key).ConfigureAwait(false) };
            }
            if (state.Safe is not null && string.CompareOrdinal(Position(state.Safe), boundary) <= 0)
            {
                await db.DeleteAsync(tables.Safe, key).ConfigureAwait(false);
                state = state with { Safe = null };
            }
        }
        var row = state.Pending ?? state.Safe;
        if (string.CompareOrdinal(position, Position(row)) <= 0)
        {
            if (state.Pending is null)
                await mirror(connection, tx, key, state.Safe!, ct).ConfigureAwait(false);
            else
                await db.ExecuteAsync($"UPDATE {tables.Pending} SET _needs_rebuild = {(tables.Postgres ? "TRUE" : "1")} WHERE _projection_key = @k", key).ConfigureAwait(false);
            return;
        }

        var current = Hydrate(row);
        var version = Version(row) + 1;
        switch (Apply(key, current, ev, values ?? MvExternalValues.Empty))
        {
            case UnsafeWindowMvApplyOutcome.Upsert up:
                await upsert(connection, tx, key, up.Row, false, ev, version, ct).ConfigureAwait(false);
                break;
            case UnsafeWindowMvApplyOutcome.Delete:
                await delete(connection, tx, key, current, state.Safe, ev, version, ct).ConfigureAwait(false);
                break;
            case UnsafeWindowMvApplyOutcome.Erase:
                await db.DeleteAsync(tables.Pending, key).ConfigureAwait(false);
                await db.DeleteAsync(tables.Safe, key).ConfigureAwait(false);
                await db.ExecuteAsync(tables.EraseSql, key, position, Version(state.Tombstone) + 1).ConfigureAwait(false);
                break;
        }
    }

    private async Task<int> RunAsync(Func<TConnection> open, CancellationToken ct,
        Func<TConnection, DbTransaction, WindowSession, Task<int>> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var connection = open();
                await connection.OpenAsync(ct).ConfigureAwait(false);
                if (tables.Dialect == WindowDialect.Sqlite)
                    await new WindowSession(tables, connection, null, ct).ExecuteAsync("PRAGMA synchronous=NORMAL").ConfigureAwait(false);
                var isolation = tables.Dialect switch
                {
                    WindowDialect.MySql => IsolationLevel.RepeatableRead,
                    WindowDialect.Postgres => IsolationLevel.ReadCommitted,
                    _ => IsolationLevel.Unspecified
                };
                await using var tx = await connection.BeginTransactionAsync(isolation, ct).ConfigureAwait(false);
                try
                {
                    var count = await operation(connection, tx, new WindowSession(tables, connection, tx, ct)).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return count;
                }
                catch
                {
                    // MySQL 1205 normally rolls back only the failed statement.
                    // A deadlock victim may already have lost its transaction.
                    if (tables.MySql)
                    {
                        try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                        catch (InvalidOperationException) when (tx.Connection is null) { }
                    }
                    throw;
                }
            }
            catch (DbException ex) when (attempt < 4 && tables.Classify(ex) != WindowFailure.Fatal)
            {
                await Task.Delay((25 << attempt) + Random.Shared.Next(25), ct).ConfigureAwait(false);
            }
        }
    }

    internal async Task<int> CatchUpAsync(Func<TConnection> open, IEventStore store, IEventTypes types,
        int limit, ILogger logger, CancellationToken ct,
        Func<WindowProcessor<TRow, TConnection>, TConnection, IDbTransaction, Event, IExternalValueAccessor, CancellationToken, Task> apply)
    {
        // Read the store outside the writer transaction. A retry must re-run
        // every guard and deserialize fresh payloads even for the same batch.
        string? resume;
        await using (var connection = open())
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            resume = await tables.ReadOrSeedAsync(new WindowSession(tables, connection, null, ct)).ConfigureAwait(false);
        }
        var since = string.IsNullOrEmpty(resume) ? null : new SortableUniqueId(resume);
        var events = (await store.ReadAllSerializableEventsAsync(since, limit).ConfigureAwait(false)).Take(limit).ToList();
        if (events.Count == 0) return 0;
        var prepared = _external is null ? null : await MvExternalValues.PrepareAsync(
            events.Select(item => item.ToEvent(types)).Where(ev => projector.GetProjectionKey(ev) is not null),
            projector.ViewName, _external.UsesExternalValue, registry, ct).ConfigureAwait(false);
        var count = await RunAsync(open, ct, async (connection, tx, db) =>
        {
            foreach (var serialized in events)
            {
                ct.ThrowIfCancellationRequested();
                var values = prepared?.GetValueOrDefault(serialized.SortableUniqueIdValue) ?? MvExternalValues.Empty;
                await apply(this, connection, tx, serialized.ToEvent(types), values, ct).ConfigureAwait(false);
            }
            await db.ExecuteAsync(tables.Advance, position: events[^1].SortableUniqueIdValue).ConfigureAwait(false);
            return events.Count;
        }).ConfigureAwait(false);
        logger.LogDebug("Unsafe window MV '{View}' caught up {Count} event(s).", projector.ViewName, count);
        return count;
    }

    internal async Task<int> PromoteAsync(Func<TConnection> open, IEventStore store, IEventTypes types,
        int limit, ILogger logger, CancellationToken ct,
        Func<TConnection, IDbTransaction, string, TRow?, bool, string, long, CancellationToken, Task> write)
    {
        var count = await RunAsync(open, ct, async (connection, tx, db) =>
        {
            var promoted = 0;
            foreach (var key in await db.CandidatesAsync(limit).ConfigureAwait(false))
            {
                var state = await db.LockAsync(key, true).ConfigureAwait(false);
                if (state is null) continue;
                var ceiling = await db.ScalarAsync(tables.PromotionCeiling).ConfigureAwait(false) as string;
                if (string.IsNullOrEmpty(ceiling) || string.CompareOrdinal(Position(state.Pending), ceiling) > 0)
                    continue;
                var fold = await ReplayAsync(key, state, ceiling, store, types, ct).ConfigureAwait(false);
                if (fold.ErasedAt is not null)
                    await db.ExecuteAsync(tables.EraseSql, key, fold.ErasedAt, fold.Erasures).ConfigureAwait(false);
                if (fold.Current is null && (fold.ErasedAt is not null || state.Tombstone is not null))
                    await db.DeleteAsync(tables.Safe, key).ConfigureAwait(false);
                else if (fold.Last is not null)
                    await write(connection, tx, key, fold.Current, fold.Deleted, fold.Last, fold.Version, ct).ConfigureAwait(false);
                await db.DeleteAsync(tables.Pending, key).ConfigureAwait(false);
                promoted++;
            }
            return promoted;
        }).ConfigureAwait(false);
        if (count > 0) logger.LogDebug("Unsafe window MV '{View}' promoted {Count} key(s).", projector.ViewName, count);
        return count;
    }

    private sealed record Fold(TRow? Current, bool Deleted, string? Last, long Version, string? ErasedAt, long Erasures);

    private async Task<Fold> ReplayAsync(string key, WindowSession.State state, string ceiling,
        IEventStore store, IEventTypes types, CancellationToken ct)
    {
        var rebuild = Convert.ToBoolean(state.Pending![NeedsRebuild]);
        var boundary = Position(state.Tombstone);
        var lower = WindowOrder.LowerBound(boundary, Position(state.Safe), rebuild);
        var safe = !rebuild && string.CompareOrdinal(Position(state.Safe), boundary) > 0 ? state.Safe : null;
        var current = Hydrate(safe);
        var deleted = Convert.ToBoolean(safe?[IsDeleted]);
        var last = Position(safe);
        var version = Version(safe);
        var erasures = Version(state.Tombstone);
        string? erasedAt = null;
        var since = string.IsNullOrEmpty(lower) ? null : new SortableUniqueId(lower);
        var combined = new Dictionary<Guid, Event>();
        foreach (var tag in projector.TagsForProjectionKey(key))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in await store.ReadSerializableEventsByTagAsync(tag, since).ConfigureAwait(false))
            {
                if (string.CompareOrdinal(item.SortableUniqueIdValue, lower) <= 0 ||
                    string.CompareOrdinal(item.SortableUniqueIdValue, ceiling) > 0 || combined.ContainsKey(item.Id)) continue;
                combined.Add(item.Id, item.ToEvent(types));
            }
        }

        IEnumerable<Event> replay = combined.Values.OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
            .Where(ev => string.Equals(projector.GetProjectionKey(ev), key, StringComparison.Ordinal));
        Dictionary<string, MvExternalValues>? prepared = null;
        if (_external is not null)
        {
            replay = replay.ToArray();
            prepared = await MvExternalValues.PrepareAsync(replay, projector.ViewName,
                _external.UsesExternalValue, registry, ct).ConfigureAwait(false);
        }
        foreach (var ev in replay)
        {
            last = ev.SortableUniqueIdValue;
            version++; // Replay counts NoChange too. Erase resets only the live counter.
            switch (Apply(key, current, ev, prepared?.GetValueOrDefault(last) ?? MvExternalValues.Empty))
            {
                case UnsafeWindowMvApplyOutcome.Upsert up:
                    current = (TRow)up.Row;
                    deleted = false;
                    break;
                case UnsafeWindowMvApplyOutcome.Delete:
                    deleted = true;
                    break;
                case UnsafeWindowMvApplyOutcome.Erase:
                    current = null;
                    deleted = false;
                    version = 0;
                    erasedAt = last;
                    erasures++;
                    break;
            }
        }
        return new Fold(current, deleted, last, version, erasedAt, erasures);
    }
}
