using System.Text;
using System.Text.Json.Serialization;
namespace Sekiban.Dcb.ExternalValues;

public readonly record struct ExternalValueRef
{
    [JsonConstructor]
    public ExternalValueRef(string ProviderName, string Id)
    {
        ArgumentException.ThrowIfNullOrEmpty(ProviderName);
        ArgumentException.ThrowIfNullOrEmpty(Id);
        this.ProviderName = ProviderName;
        this.Id = Id;
    }
    public string ProviderName { get; }
    public string Id { get; }
    public void Deconstruct(out string providerName, out string id) => (providerName, id) = (ProviderName, Id);
}

public readonly struct ExternalValue
{
    private ExternalValue(ReadOnlyMemory<byte> bytes) { Bytes = bytes; IsPresent = true; }
    public bool IsPresent { get; }
    public ReadOnlyMemory<byte> Bytes { get; }
    public static ExternalValue Absent => default;
    public static ExternalValue Present(ReadOnlyMemory<byte> bytes) => new(bytes);
    public static ExternalValue Present(string utf8Text) => new(Encoding.UTF8.GetBytes(utf8Text));
}

public sealed class ExternalValueUnavailableException : Exception
{
    public ExternalValueUnavailableException(ExternalValueRef reference, Exception innerException)
        : base($"External value '{reference.ProviderName}/{reference.Id}' is unavailable.", innerException) => Reference = reference;
    public ExternalValueRef Reference { get; }
}
