using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;

namespace Sekiban.Dcb.MaterializedView;

/// <summary>
/// Optional native apply capability. With Enforced SQL policy, applications must allow the
/// DELETE or UPDATE statements their projector returns for deletion events.
/// </summary>
public interface IMvExternalValueContext
{
    /// <summary>Synchronous prefetched values. Undeclared or filtered references throw InvalidOperationException.</summary>
    IExternalValueAccessor Values { get; }

    /// <summary>
    /// Prefer Values. Direct provider calls run while the transaction and registry lock are held.
    /// An ExternalValueUnavailableException from such a call triggers the same per-view retry as prefetch.
    /// </summary>
    IExternalValueProviderRegistry? Providers { get; }
}

/// <summary>Opts a classic view into prefetch before opening the apply connection.</summary>
public interface IMvExternalValueProjector : IMaterializedViewProjector, IExternalValueProjector
{
    /// <summary>Accept only references needed by this view. All are accepted by default.</summary>
    bool UsesExternalValue(ExternalValueRef reference) => true;
}

internal sealed class MvProviderNotRegisteredException(string name)
    : Exception($"External value provider '{name}' is not registered.");

internal sealed class MvExternalRetry
{
    private const int InitialSeconds = 1;
    private const int MaximumSeconds = 60;
    private int _seconds;
    public DateTimeOffset? RetryAt { get; private set; }

    public void Schedule(DateTimeOffset now, TimeSpan minimum = default)
    {
        _seconds = Math.Clamp(_seconds * 2, InitialSeconds, MaximumSeconds);
        var delay = TimeSpan.FromSeconds(_seconds);
        RetryAt = now + (minimum > delay ? minimum : delay);
    }

    public void Reset()
    {
        RetryAt = null;
        _seconds = 0;
    }

    public static string? UnavailableMessage(Exception? error)
    {
        for (; error != null; error = error.InnerException)
        {
            if (error is ExternalValueUnavailableException unavailable)
                return $"External value provider '{unavailable.Reference.ProviderName}' is unavailable.";
        }
        return null;
    }
}

internal delegate Task<IReadOnlyList<MvSqlStatementDto>> MvApplyEvent(
    SerializableEvent ev, IMvTableBindings tables, IMvApplyQueryPort port, string position, CancellationToken ct);

internal sealed class MvExternalValues(Dictionary<ExternalValueRef, ExternalValue> values) : IExternalValueAccessor
{
    public static readonly MvExternalValues Empty = new([]);

    public ExternalValue Get(ExternalValueRef reference) =>
        values.TryGetValue(reference, out var value) ? value :
            throw new InvalidOperationException("External value was not declared and accepted for this event.");

    public static async Task<Dictionary<string, MvExternalValues>> PrepareAsync(
        IReadOnlyList<SerializableEvent> events, Func<SerializableEvent, Event> deserialize,
        IMvExternalValueProjector projector, IExternalValueProviderRegistry? registry, CancellationToken ct)
    {
        var declarations = new Dictionary<string, ExternalValueRef[]>();
        foreach (var ev in events)
        {
            if (deserialize(ev).Payload is not IReferencesExternalValues payload) continue;
            var refs = Guard(new(projector.ViewName, "refs"), ct,
                () => payload.GetExternalValueRefs().Distinct().ToArray());
            declarations.Add(ev.SortableUniqueIdValue, refs.Where(projector.UsesExternalValue).ToArray());
        }

        // Materialize every resolution before the first provider read.
        var groups = declarations.Values.SelectMany(refs => refs).Distinct()
            .GroupBy(reference => reference.ProviderName)
            .Select(group =>
            {
                var provider = Guard(group.First(), ct, () =>
                    registry != null && registry.TryGet(group.Key, out var found) ? found : null);
                return (Group: group, Provider: provider ?? throw new MvProviderNotRegisteredException(group.Key));
            }).ToArray();

        var batch = new Dictionary<ExternalValueRef, ExternalValue>();
        foreach (var (group, provider) in groups)
        {
            var ids = group.Select(reference => reference.Id).ToArray();
            try
            {
                var result = await provider.GetManyAsync(ids, ct).ConfigureAwait(false);
                foreach (var reference in group)
                {
                    if (!result.TryGetValue(reference.Id, out var value))
                        throw new ExternalValueUnavailableException(reference, new KeyNotFoundException());
                    batch.Add(reference, value);
                }
            }
            catch (Exception ex) when (ShouldWrap(ex, ct))
            {
                throw new ExternalValueUnavailableException(group.First(), ex);
            }
        }

        return declarations.ToDictionary(pair => pair.Key,
            pair => new MvExternalValues(pair.Value.ToDictionary(reference => reference, reference => batch[reference])));
    }

    private static T Guard<T>(ExternalValueRef reference, CancellationToken ct, Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ShouldWrap(ex, ct))
        {
            throw new ExternalValueUnavailableException(reference, ex);
        }
    }

    private static bool ShouldWrap(Exception ex, CancellationToken ct) =>
        ex is not ExternalValueUnavailableException && !(ex is OperationCanceledException && ct.IsCancellationRequested);
}
