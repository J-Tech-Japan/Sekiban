using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Testing;
namespace Sekiban.Dcb.Tests.ExternalValueContracts;

public class ExternalValueContractTests
{
    [Fact]
    public void ReferencesAndEventPayloadRoundTripWithReflectionAndGeneratedMetadata()
    {
        var reference = new ExternalValueRef("provider", "日本語/id");
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
        };
        Assert.Equal(reference, JsonSerializer.Deserialize<ExternalValueRef>(JsonSerializer.Serialize(reference, options), options));
        Assert.Equal(reference, JsonSerializer.Deserialize(JsonSerializer.Serialize(reference, ContractJsonContext.Default.ExternalValueRef),
            ContractJsonContext.Default.ExternalValueRef));

        var payload = new ReferencesDeclared([reference, new ExternalValueRef("other", "second")]);
        var reflected = JsonSerializer.Deserialize<ReferencesDeclared>(JsonSerializer.Serialize(payload, options), options)!;
        var generated = JsonSerializer.Deserialize(JsonSerializer.Serialize(payload, ContractJsonContext.Default.ReferencesDeclared),
            ContractJsonContext.Default.ReferencesDeclared)!;
        Assert.Equal(payload.References, reflected.References);
        Assert.Equal(payload.References, generated.References);
    }

    [Fact]
    public void DelegateRegistrationSkipsKeyedProviderDescriptors()
    {
        var services = new ServiceCollection();
        var keyed = new TypedProvider();
        services.AddKeyedSingleton<IExternalValueProvider>("keyed", keyed);
        services.AddSekibanDcbExternalValueProvider("delegate", (_, _) => ValueTask.FromResult(ExternalValue.Absent));
        using var container = services.BuildServiceProvider();
        Assert.Same(keyed, container.GetRequiredKeyedService<IExternalValueProvider>("keyed"));
        var registry = container.GetRequiredService<IExternalValueProviderRegistry>();
        Assert.Equal(new[] { "delegate" }, registry.ProviderNames);
        Assert.Throws<InvalidOperationException>(() =>
            services.AddSekibanDcbExternalValueProvider("delegate", (_, _) => ValueTask.FromResult(ExternalValue.Absent)));
    }

    public sealed record ReferencesDeclared(List<ExternalValueRef> References) : Sekiban.Dcb.Events.IEventPayload;

    [Fact]
    public void ValuesValidateRefsAndDistinguishEmptyFromAbsent()
    {
        Assert.Throws<ArgumentException>(() => new ExternalValueRef("", "id"));
        Assert.Throws<ArgumentException>(() => new ExternalValueRef("provider", ""));
        Assert.Throws<ArgumentNullException>(() => new ExternalValueRef(null!, "id"));
        Assert.False(ExternalValue.Absent.IsPresent);
        Assert.Empty(ExternalValue.Absent.Bytes.ToArray());
        Assert.True(ExternalValue.Present(ReadOnlyMemory<byte>.Empty).IsPresent);
        Assert.Equal("日本語", Encoding.UTF8.GetString(ExternalValue.Present("日本語").Bytes.Span));
        Assert.Equal(new ExternalValueRef("p", "id"), new ExternalValueRef("p", "id"));
    }

    [Fact]
    public async Task DefaultBatchStartsDistinctReadsConcurrentlyAndReturnsEveryId()
    {
        var provider = new ConcurrentProvider();
        IExternalValueProvider contract = provider;
        var pending = contract.GetManyAsync(["a", "b", "a"], default);
        Assert.Equal(2, provider.Reads);
        provider.Completion.SetResult(ExternalValue.Present("ok"));
        var values = await pending;
        Assert.Equal(2, values.Count);
        Assert.True(values["a"].IsPresent);
        Assert.True(values["b"].IsPresent);
    }

    [Fact]
    public async Task DefaultBatchPropagatesUnavailableAndInMemoryTracksReadsAndDeletion()
    {
        var memory = new InMemoryExternalValueProvider("memory");
        memory.Set("id", ExternalValue.Present("value"));
        Assert.True((await memory.GetAsync("id", default)).IsPresent);
        memory.Delete("id");
        Assert.False((await memory.GetAsync("id", default)).IsPresent);
        memory.SetUnavailable(true);
        IExternalValueProvider provider = memory;
        var error = await Assert.ThrowsAsync<ExternalValueUnavailableException>(
            async () => await provider.GetManyAsync(["id", "id"], default));
        Assert.Equal(new ExternalValueRef("memory", "id"), error.Reference);
        Assert.NotNull(error.InnerException);
        Assert.Equal(3, memory.ReadCount);
    }

    [Fact]
    public async Task DiRegistersDelegatesAndTypesAndRejectsDuplicatesAndUnknownNames()
    {
        var services = new ServiceCollection();
        services.AddSekibanDcbExternalValueProvider("delegate", (id, ct) => ValueTask.FromResult(ExternalValue.Present(id)));
        services.AddSekibanDcbExternalValueProvider<TypedProvider>();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddSekibanDcbExternalValueProvider("delegate", (id, ct) => ValueTask.FromResult(ExternalValue.Absent)));
        using var container = services.BuildServiceProvider();
        var registry = container.GetRequiredService<IExternalValueProviderRegistry>();
        Assert.Same(registry, container.GetRequiredService<IExternalValueProviderRegistry>());
        Assert.Equal(2, registry.ProviderNames.Count);
        Assert.Equal("id", Encoding.UTF8.GetString((await registry.Get("delegate").GetAsync("id", default)).Bytes.Span));
        Assert.IsType<TypedProvider>(registry.Get("typed"));
        Assert.False(registry.TryGet("unknown", out _));
        Assert.Contains("unknown", Assert.Throws<KeyNotFoundException>(() => registry.Get("unknown")).Message);

        services.AddSekibanDcbExternalValueProvider<TypedProvider>();
        using var duplicates = services.BuildServiceProvider();
        Assert.Contains("typed", Assert.Throws<InvalidOperationException>(
            () => duplicates.GetRequiredService<IExternalValueProviderRegistry>()).Message);
        var mixed = new ServiceCollection();
        mixed.AddSekibanDcbExternalValueProvider<TypedProvider>();
        mixed.AddSekibanDcbExternalValueProvider("typed", (_, _) => ValueTask.FromResult(ExternalValue.Absent));
        using var mixedContainer = mixed.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => mixedContainer.GetRequiredService<IExternalValueProviderRegistry>());
    }

    [Fact]
    public void AccessorHelpersDeserializePresentAndReturnDefaultForAbsent()
    {
        var reference = new ExternalValueRef("p", "id");
        var accessor = new FixedAccessor(ExternalValue.Present("{\"Name\":\"hello\"}"));
        Assert.Equal("hello", accessor.GetJson(reference, ContractJsonContext.Default.JsonValue)!.Name);
        Assert.Equal("hello", accessor.GetJson<JsonValue>(reference)!.Name);
        Assert.Contains("hello", accessor.GetString(reference)!);
        accessor.Value = ExternalValue.Absent;
        Assert.Null(accessor.GetJson(reference, ContractJsonContext.Default.JsonValue));
        Assert.Null(accessor.GetJson<JsonValue>(reference));
        Assert.Null(accessor.GetString(reference));
    }

    [Fact]
    public void CryptoRoundTripAndShreddingAndCorruption()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var encrypted = ExternalValueCrypto.Encrypt("immutable-key", key, "secret"u8);
        var accessor = new FixedAccessor(ExternalValue.Present(key));
        Assert.Equal(12, encrypted.Nonce.Length);
        Assert.Equal(16, encrypted.Tag.Length);
        Assert.Equal(new ExternalValueRef("keys", "immutable-key"), ExternalValueCrypto.KeyRef("keys", encrypted));
        Assert.True(ExternalValueCrypto.TryDecrypt(accessor, "keys", encrypted, out var plaintext));
        Assert.Equal("secret", Encoding.UTF8.GetString(plaintext));
        var second = ExternalValueCrypto.Encrypt("immutable-key", key, "secret"u8);
        Assert.NotEqual(encrypted.Nonce, second.Nonce);
        encrypted.Ciphertext[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => ExternalValueCrypto.TryDecrypt(accessor, "keys", encrypted, out _));
        accessor.Value = ExternalValue.Absent;
        Assert.False(ExternalValueCrypto.TryDecrypt(accessor, "keys", encrypted, out var absent));
        Assert.Empty(absent);
        Assert.Throws<ArgumentException>(() => ExternalValueCrypto.Encrypt("key", new byte[16], []));
        accessor.Value = ExternalValue.Present(new byte[16]);
        Assert.Throws<ArgumentException>(() => ExternalValueCrypto.TryDecrypt(accessor, "keys", encrypted, out _));
    }

    public sealed record JsonValue(string Name);
    public sealed class TypedProvider : IExternalValueProvider
    {
        public string ProviderName => "typed";
        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken) => ValueTask.FromResult(ExternalValue.Absent);
    }
    private sealed class ConcurrentProvider : IExternalValueProvider
    {
        public int Reads;
        public TaskCompletionSource<ExternalValue> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProviderName => "concurrent";
        public ValueTask<ExternalValue> GetAsync(string id, CancellationToken cancellationToken)
        {
            Reads++;
            return new(Completion.Task);
        }
    }
    private sealed class FixedAccessor(ExternalValue value) : IExternalValueAccessor
    {
        public ExternalValue Value = value;
        public ExternalValue Get(ExternalValueRef reference) => Value;
    }
}

[JsonSerializable(typeof(ExternalValueRef))]
[JsonSerializable(typeof(ExternalValueContractTests.ReferencesDeclared))]
[JsonSerializable(typeof(ExternalValueContractTests.JsonValue))]
internal partial class ContractJsonContext : JsonSerializerContext;
