namespace Sekiban.Dcb.ExternalValues;

internal static class ExternalValueProjectorRegistration
{
    // Core cannot reference the two facade model assemblies, whose capability interfaces share a full name.
    internal static bool UsesExternalValues(Type type) => type.GetInterfaces().Any(candidate =>
        candidate.IsGenericType && candidate.GetGenericTypeDefinition().FullName is
            "Sekiban.Dcb.MultiProjections.ICoreMultiProjectorWithExternalValues`1" or
            "Sekiban.Dcb.MultiProjections.IMultiProjectorWithExternalValues`1");

    internal static void Reject(Type type)
    {
        if (UsesExternalValues(type))
            throw new InvalidOperationException($"Projector '{type.Name}' uses external values. Use RegisterProjectorWithExternalValues; custom serialization with external values is not supported.");
    }
}
