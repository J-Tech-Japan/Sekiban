using System.Collections.Concurrent;
using Sekiban.Dcb.ExternalValues;
namespace Sekiban.Dcb.Testing;

public sealed class InMemoryExternalValueProvider(string providerName) : IExternalValueProvider
{
    private readonly ConcurrentDictionary<string, ExternalValue> _values = new(StringComparer.Ordinal);
    private volatile bool _unavailable;
    private int _readCount;
    public string ProviderName { get; } = !string.IsNullOrEmpty(providerName)
        ? providerName : throw new ArgumentException("Provider name must be nonempty.", nameof(providerName));
    public int ReadCount => Volatile.Read(ref _readCount);
    public void Set(string id, ExternalValue value) => _values[id] = value;
    public void Delete(string id) => _values.TryRemove(id, out _);
    public void SetUnavailable(bool unavailable) => _unavailable = unavailable;
    public ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _readCount);
        if (_unavailable)
            throw new ExternalValueUnavailableException(new(ProviderName, id), new InvalidOperationException("Provider is unavailable."));
        return ValueTask.FromResult(_values.TryGetValue(id, out var value) ? value : ExternalValue.Absent);
    }
}
