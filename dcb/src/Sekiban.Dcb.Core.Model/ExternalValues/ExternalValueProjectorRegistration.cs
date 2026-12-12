namespace Sekiban.Dcb.ExternalValues;

/// <summary>Marks projectors that require declared external values for projection.</summary>
public interface IExternalValueProjector;

/// <summary>Marks projectors that supply custom snapshot serialization.</summary>
public interface ICustomSerializedProjector;

internal static class ExternalValueProjectorRegistration
{
    // Marker assignability works without preserving reflected interface metadata for trimming.
    internal static bool UsesExternalValues(Type type) => typeof(IExternalValueProjector).IsAssignableFrom(type);

    internal static void RejectCustomSerialization(Type type)
    {
        if (typeof(ICustomSerializedProjector).IsAssignableFrom(type))
            throw new InvalidOperationException($"Projector '{type.Name}' uses custom serialization; custom serialization with external values is not supported.");
    }

    internal static void Reject(Type type)
    {
        if (UsesExternalValues(type))
            throw new InvalidOperationException($"Projector '{type.Name}' uses external values. Use RegisterProjectorWithExternalValues; custom serialization with external values is not supported.");
    }
}
