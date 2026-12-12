namespace Sekiban.Dcb.ExternalValues;

/// <summary>Synchronous access without I/O. An undeclared event reference throws InvalidOperationException.</summary>
public interface IExternalValueAccessor
{
    ExternalValue Get(ExternalValueRef reference);
}
