using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sekiban.Dcb.ExternalValues;

public static class ExternalValueServiceCollectionExtensions
{
    public static IServiceCollection AddSekibanDcbExternalValueProvider(
        this IServiceCollection services, string providerName,
        Func<string, CancellationToken, ValueTask<ExternalValue>> getAsync)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerName);
        ArgumentNullException.ThrowIfNull(getAsync);
        if (services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IExternalValueProvider) &&
            descriptor.ImplementationInstance is DelegateProvider provider && provider.ProviderName == providerName))
            throw new InvalidOperationException($"External value provider '{providerName}' is already registered.");
        services.AddSingleton<IExternalValueProvider>(new DelegateProvider(providerName, getAsync));
        services.TryAddSingleton<IExternalValueProviderRegistry, ProviderRegistry>();
        return services;
    }

    public static IServiceCollection AddSekibanDcbExternalValueProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, IExternalValueProvider
    {
        services.AddSingleton<IExternalValueProvider, TProvider>();
        services.TryAddSingleton<IExternalValueProviderRegistry, ProviderRegistry>();
        return services;
    }

    private sealed class DelegateProvider(string providerName, Func<string, CancellationToken, ValueTask<ExternalValue>> getAsync)
        : IExternalValueProvider
    {
        public string ProviderName => providerName;
        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken) => getAsync(id, cancellationToken);
    }

    private sealed class ProviderRegistry : IExternalValueProviderRegistry
    {
        private readonly Dictionary<string, IExternalValueProvider> _providers = new(StringComparer.Ordinal);
        public ProviderRegistry(IEnumerable<IExternalValueProvider> providers)
        {
            foreach (var provider in providers)
            {
                ArgumentException.ThrowIfNullOrEmpty(provider.ProviderName);
                if (!_providers.TryAdd(provider.ProviderName, provider))
                    throw new InvalidOperationException($"External value provider '{provider.ProviderName}' is already registered.");
            }
        }
        public IReadOnlyCollection<string> ProviderNames => _providers.Keys.ToArray();
        public bool TryGet(string providerName, out IExternalValueProvider provider) => _providers.TryGetValue(providerName, out provider!);
        public IExternalValueProvider Get(string providerName) => TryGet(providerName, out var provider)
            ? provider : throw new KeyNotFoundException($"External value provider '{providerName}' is not registered.");
    }
}
