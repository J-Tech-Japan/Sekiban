using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
namespace Sekiban.Dcb.ExternalValues;

public static class ExternalValueAccessorExtensions
{
    public static T? GetJson<T>(this IExternalValueAccessor accessor, ExternalValueRef reference, JsonTypeInfo<T> typeInfo)
    {
        var value = accessor.Get(reference);
        return value.IsPresent ? JsonSerializer.Deserialize(value.Bytes.Span, typeInfo) : default;
    }

    [RequiresUnreferencedCode("Use the JsonTypeInfo overload for trimming.")]
    [RequiresDynamicCode("Use the JsonTypeInfo overload for native AOT.")]
    public static T? GetJson<T>(this IExternalValueAccessor accessor, ExternalValueRef reference, JsonSerializerOptions? options = null)
    {
        var value = accessor.Get(reference);
        return value.IsPresent ? JsonSerializer.Deserialize<T>(value.Bytes.Span, options) : default;
    }

    public static string? GetString(this IExternalValueAccessor accessor, ExternalValueRef reference)
    {
        var value = accessor.Get(reference);
        return value.IsPresent ? Encoding.UTF8.GetString(value.Bytes.Span) : null;
    }
}
