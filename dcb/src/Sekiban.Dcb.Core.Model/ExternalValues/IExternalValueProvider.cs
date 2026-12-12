namespace Sekiban.Dcb.ExternalValues;

/// <summary>
/// Values under an id are immutable. Return Absent only for confirmed deletion or nonexistence
/// established by a strongly consistent read or tombstone. All other failures, including store outages, timeouts and eventual
/// consistency misses, must throw ExternalValueUnavailableException. Providers own caching and batching.
/// </summary>
public interface IExternalValueProvider
{
    string ProviderName { get; }
    ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Fetches distinct ids concurrently and returns every id. Overrides may batch requests.
    /// An id missing from an overridden result is treated by callers as Unavailable, never Absent.
    /// </summary>
    async ValueTask<IReadOnlyDictionary<string, ExternalValue>> GetManyAsync(
        IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(ids.Distinct(StringComparer.Ordinal).Select(async id =>
            new KeyValuePair<string, ExternalValue>(id, await GetAsync(id, cancellationToken))));
        return results.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }
}

public interface IReferencesExternalValues
{
    IEnumerable<ExternalValueRef> GetExternalValueRefs();
}

public interface IExternalValueProviderRegistry
{
    IReadOnlyCollection<string> ProviderNames { get; }
    bool TryGet(string providerName, out IExternalValueProvider provider);
    /// <summary>Gets a provider, or throws KeyNotFoundException naming an unknown provider.</summary>
    IExternalValueProvider Get(string providerName);
}
