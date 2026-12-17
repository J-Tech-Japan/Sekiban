using System.Reflection;

namespace Sekiban.Dcb.MaterializedView.ApiSurfaceVerifier;

/// <summary>Minimum additive SEK-G103 surface, alongside the published assembly compatibility baseline.</summary>
internal static class GuardApiBaseline
{
    public static void VerifyProvider(Assembly assembly, string provider)
    {
        var prefix = $"Sekiban.Dcb.MaterializedView.{provider}.UnsafeWindowMv" +
            (provider == "Postgres" ? "" : provider);
        foreach (var role in new[] { "CatchUpWorker", "Promoter" })
        {
            var type = assembly.GetType(prefix + role + "`1", true)!;
            var constructors = type.GetConstructors().Select(c => c.GetParameters()).ToArray();
            var original = constructors.Single(c => c.Length == 7 && c[^1].IsOptional &&
                c[^1].ParameterType.FullName == "System.Int32");
            if (!constructors.Any(c => c.Length == 8 && !c[^2].IsOptional && !c[^1].IsOptional &&
                c[^1].ParameterType.FullName == "Sekiban.Dcb.ExternalValues.IExternalValueProviderRegistry" &&
                c.Take(7).Select(p => p.ParameterType).SequenceEqual(original.Select(p => p.ParameterType))))
                throw new InvalidOperationException($"Missing registry constructor on {type.Name}.");
        }
    }

    public static void Verify(Assembly candidate)
    {
        const string ns = "Sekiban.Dcb.MaterializedView.";
        var apply = candidate.GetType(ns + "UnsafeWindowMvApplyOutcome", true)!;
        var erase = apply.GetNestedType("Erase");
        if (erase is not { IsSealed: true } || erase.BaseType != apply ||
            erase.GetProperty("ProjectionKey")?.PropertyType.FullName != "System.String" ||
            !erase.GetConstructors().Any(c => c.GetParameters() is [{ ParameterType.FullName: "System.String" }]))
            throw new InvalidOperationException("The additive Erase(string ProjectionKey) case is missing.");

        var outcome = candidate.GetType(ns + "MvCatchUpOutcome", throwOnError: true)!;
        if (!Equals(outcome.GetField("Superseded")?.GetRawConstantValue(), 7))
        {
            throw new InvalidOperationException("The additive Superseded = 7 baseline is missing.");
        }

        var retirement = candidate.GetType(ns + "IMvVersionRetirement", true)!;
        var retire = retirement.GetMethod("RetireAsync");
        var result = candidate.GetType(ns + "MvRetirementResult", true)!;
        if (!retirement.IsInterface || retire is null ||
            !retire.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(
                ["System.String", "System.Int32", "System.Int32", "System.String", "System.Threading.CancellationToken"]) ||
            !retire.GetParameters().Skip(3).All(p => p.IsOptional) ||
            retire.ReturnType.GetGenericTypeDefinition().FullName != "System.Threading.Tasks.Task`1" ||
            retire.ReturnType.GenericTypeArguments.Single() != result ||
            result.GetProperty("Outcome")?.PropertyType.FullName != ns + "MvRetirementOutcome" ||
            result.GetProperty("Message")?.PropertyType.FullName != "System.String" ||
            candidate.GetType(ns + "MvVersionRetiredException", true)!.BaseType?.FullName != "System.InvalidOperationException" ||
            candidate.GetType(ns + "MvOptions", true)!.GetProperty("EnableVersionRetirement")?.PropertyType.FullName != "System.Boolean" ||
            !Equals(candidate.GetType(ns + "MvTransition", true)!.GetField("Retire")?.GetRawConstantValue(), 8) ||
            !Equals(outcome.GetField("Retired")?.GetRawConstantValue(), 9))
            throw new InvalidOperationException("The additive version retirement baseline changed.");

        const string external = "Sekiban.Dcb.ExternalValues.";
        var window = candidate.GetType(ns + "IUnsafeWindowMvExternalValueProjector`1", true)!;
        if (!window.IsPublic || !window.IsInterface ||
            !window.GetInterfaces().Any(t => t.FullName == external + "IExternalValueProjector") ||
            !window.GetInterfaces().Any(t => t.IsGenericType && t.GetGenericTypeDefinition().FullName == ns + "IUnsafeWindowMvProjector`1") ||
            window.GetMethod("UsesExternalValue") is not { IsAbstract: false, ReturnType.FullName: "System.Boolean" } uses ||
            uses.GetParameters().Single().ParameterType.FullName != external + "ExternalValueRef" ||
            window.GetMethod("Apply") is not { } fold || fold.ReturnType != apply ||
            fold.GetParameters() is not [var row, var ev, var values] || row.ParameterType != window.GetGenericArguments()[0] ||
            ev.ParameterType.FullName != "Sekiban.Dcb.Events.Event" ||
            values.ParameterType.FullName != external + "IExternalValueAccessor" ||
            !window.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).Any(m =>
                !m.IsAbstract && m.Name.EndsWith(".Apply", StringComparison.Ordinal) && m.GetParameters().Length == 2))
            throw new InvalidOperationException("The unsafe-window external value projector contract changed.");

        var context = candidate.GetType(ns + "IMvExternalValueContext", true)!;
        var projector = candidate.GetType(ns + "IMvExternalValueProjector", true)!;
        var filter = projector.GetMethod("UsesExternalValue");
        var factory = candidate.GetType(ns + "NativeMvApplyHostFactory", true)!;
        if (!Equals(outcome.GetField("ExternalValueUnavailable")?.GetRawConstantValue(), 8) ||
            !context.IsInterface || !projector.IsInterface ||
            context.GetProperty("Values")?.PropertyType.FullName != external + "IExternalValueAccessor" ||
            context.GetProperty("Providers")?.PropertyType.FullName != external + "IExternalValueProviderRegistry" ||
            !projector.GetInterfaces().Any(type => type.FullName == external + "IExternalValueProjector") ||
            !projector.GetInterfaces().Any(type => type.FullName == ns + "IMaterializedViewProjector") ||
            filter is not { IsAbstract: false, ReturnType.FullName: "System.Boolean" } ||
            filter.GetParameters().Single().ParameterType.FullName != external + "ExternalValueRef" ||
            !factory.GetConstructors().Any(ctor => ctor.GetParameters() is [var views, var events, var storage, var providers] &&
                views.ParameterType.GetGenericTypeDefinition().FullName == "System.Collections.Generic.IEnumerable`1" &&
                views.ParameterType.GenericTypeArguments.Single().FullName == ns + "IMaterializedViewProjector" &&
                events.ParameterType.FullName == "Sekiban.Dcb.Domains.IEventTypes" &&
                storage.ParameterType.FullName == ns + "IMvStorageInfoProvider" &&
                providers.ParameterType.FullName == external + "IExternalValueProviderRegistry"))
            throw new InvalidOperationException("The additive external value baseline changed.");

        var registry = candidate.GetType(ns + "IMvRegistryStore", throwOnError: true)!;
        var capability = registry.GetProperty("SupportsApplyLocking");
        if (capability?.PropertyType.FullName != "System.Boolean" ||
            capability.GetMethod is not { IsAbstract: false })
            throw new InvalidOperationException("The default SupportsApplyLocking capability is missing.");

        var method = registry.GetMethod("LockEntriesForApplyAsync");
        var expectedParameters = new[]
        {
            "System.String", "System.String", "System.Int32", "System.Data.IDbTransaction", "System.Threading.CancellationToken"
        };
        if (method is null || method.IsAbstract ||
            !method.GetParameters().Select(parameter => parameter.ParameterType.FullName).SequenceEqual(expectedParameters) ||
            !method.GetParameters()[^1].IsOptional ||
            method.ReturnType.GetGenericTypeDefinition().FullName != "System.Threading.Tasks.Task`1" ||
            method.ReturnType.GenericTypeArguments[0].GetGenericTypeDefinition().FullName != "System.Collections.Generic.IReadOnlyList`1" ||
            method.ReturnType.GenericTypeArguments[0].GenericTypeArguments[0].FullName != ns + "MvRegistryEntry")
        {
            throw new InvalidOperationException("The default-implemented LockEntriesForApplyAsync baseline changed.");
        }
    }
}
