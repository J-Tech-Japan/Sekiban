using System.IO.Compression;
using System.Xml.Linq;

namespace Sekiban.Dcb.TemplateValidation;

internal static class PackageArtifactValidator
{
    private const string AzureQueuePackageId = "Sekiban.Dcb.Orleans.AzureQueue";
    private const string PostgresPackageId = "Sekiban.Dcb.Postgres";
    private const string ResultBoxesPackageId = "ResultBoxes";

    // ResultBoxes dependency ratchet (DCB 11: ResultBox only on the WithResult surface).
    // Exactly the packages whose nuspec reaches ResultBoxes, directly or through other packages of
    // this set, in a dependency group (checked per net10.0 / net11.0 group). The list is exact in
    // both directions: a package outside it that reaches ResultBoxes fails, and a listed package
    // that no longer reaches it fails too. The list may only shrink; it is now the final set, the four
    // WithResult packages. Kept in ordinal order.
    internal static readonly string[] ResultBoxesAllowedPackageIds =
    [
        "Sekiban.Dcb.Orleans.WithResult",
        "Sekiban.Dcb.WithResult",
        "Sekiban.Dcb.WithResult.Model",
        "Sekiban.Dcb.WithResult.Testing"
    ];

    // resultBoxesAllowedSubset can only narrow the allowed set (offline harness cases); it never adds a package.
    internal static void Validate(string directory, string expectedVersion, IReadOnlyCollection<string>? resultBoxesAllowedSubset = null)
    {
        directory = Path.GetFullPath(directory);
        Assert(Directory.Exists(directory), $"Package output directory does not exist: {directory}");

        var packages = Directory.EnumerateFiles(directory, "*.nupkg", SearchOption.TopDirectoryOnly)
            .Where(path => !path.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert(packages.Length == PackageManifest.PackageIds.Length,
            $"Expected exactly {PackageManifest.PackageIds.Length} DCB packages, found {packages.Length}.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var nuspecs = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        foreach (var packagePath in packages)
        {
            using var archive = ZipFile.OpenRead(packagePath);
            var nuspecEntry = archive.Entries.SingleOrDefault(entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
            Assert(nuspecEntry is not null, $"Package {packagePath} does not contain a nuspec.");
            using var stream = nuspecEntry!.Open();
            var document = XDocument.Load(stream);
            var id = document.Descendants().Single(element => element.Name.LocalName == "id").Value.Trim();
            var version = document.Descendants().Single(element => element.Name.LocalName == "version").Value.Trim();
            Assert(ids.Add(id), $"Duplicate package ID {id} in the local feed.");
            Assert(PackageManifest.PackageIds.Contains(id, StringComparer.Ordinal), $"Unexpected package ID {id}.");
            Assert(version == expectedVersion, $"Package {id} must be version {expectedVersion}, found {version}.");
            nuspecs[id] = document;
        }

        foreach (var (id, document) in nuspecs)
        {
            var groups = document.Descendants().Where(element => element.Name.LocalName == "group" && element.Parent?.Name.LocalName == "dependencies").ToArray();
            Assert(groups.Length == 2 && groups.Select(group => group.Attribute("targetFramework")?.Value).ToHashSet().SetEquals(["net10.0", "net11.0"]),
                $"{id} must have exactly net10.0 and net11.0 dependency groups, without net9.0.");
            ValidateFrameworkGroups(id, expectedVersion,
                groups.Single(group => group.Attribute("targetFramework")?.Value == "net10.0"),
                groups.Single(group => group.Attribute("targetFramework")?.Value == "net11.0"));
        }
        Assert(ids.SetEquals(PackageManifest.PackageIds), "The local package feed is not the exact DCB package set.");
        foreach (var tfm in new[] { "net10.0", "net11.0" })
        {
            var runtimeVersion = tfm == "net10.0" ? "10.0.16" : "11.0.1";
            ValidateDependency(nuspecs[PostgresPackageId], tfm, "Microsoft.EntityFrameworkCore.Relational", runtimeVersion);
            ValidateDependency(nuspecs["Sekiban.Dcb.Core"], tfm, "Microsoft.Extensions.Logging.Abstractions", runtimeVersion);
            ValidateDependency(nuspecs["Sekiban.Dcb.Sqlite"], tfm, "Microsoft.Data.Sqlite", runtimeVersion);
            ValidateDependency(nuspecs[AzureQueuePackageId], tfm, "Azure.Storage.Queues", "12.28.2");
            ValidateDependency(nuspecs[AzureQueuePackageId], tfm, "Microsoft.Orleans.Streaming.AzureStorage", "10.4.2");
        }
        Assert(!DependencyIds(nuspecs["Sekiban.Dcb.Orleans.Core"]).Any(IsAzureDependency),
            "Sekiban.Dcb.Orleans.Core must remain Azure-free.");
        ValidateResultBoxesRatchet(nuspecs, resultBoxesAllowedSubset);
        Console.WriteLine($"Package artifact validation passed: {ids.Count} packages, net10.0 groups on the 10.x platform line, net11.0 groups differing only by the 11.x platform upgrades, PostgreSQL relational closure, Azure-free Core, Azure Queue groups, and the ResultBoxes ratchet ({ResultBoxesAllowedPackageIds.Length} allowed).");
    }

    private static string? ElevenLineVersion(string dependencyId) =>
        dependencyId.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) ||
        dependencyId.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
        dependencyId == "Microsoft.Data.Sqlite" ? "11.0.1"
        : dependencyId is "Npgsql" or "Npgsql.EntityFrameworkCore.PostgreSQL" ? "11.0.0"
        : null;

    private static string TenLineVersion(string dependencyId) =>
        dependencyId is "Npgsql" or "Npgsql.EntityFrameworkCore.PostgreSQL" ? "10.0.4" : "10.0.16";

    private static int? MinimumMajor(string version)
    {
        var minimum = version.Trim();
        if (minimum.StartsWith('[') || minimum.StartsWith('('))
            minimum = minimum[1..^1].Split(',', 2)[0].Trim();

        // An omitted version or an upper-only range has no minimum.
        if (minimum.Length == 0) return null;
        var end = minimum.IndexOfAny(['.', '-', '+']);
        return int.Parse(end < 0 ? minimum : minimum[..end], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void ValidateFrameworkGroups(string id, string expectedVersion, XElement net10, XElement net11)
    {
        static Dictionary<string, XElement> Index(XElement group) =>
            group.Elements().Where(element => element.Name.LocalName == "dependency")
                .ToDictionary(element => element.Attribute("id")?.Value ?? "", StringComparer.Ordinal);
        static string Attributes(XElement element, bool withVersion) =>
            string.Join(";", element.Attributes()
                .Where(attribute => withVersion || attribute.Name.LocalName != "version")
                .OrderBy(attribute => attribute.Name.LocalName, StringComparer.Ordinal)
                .Select(attribute => $"{attribute.Name.LocalName}={attribute.Value}"));

        var net10Dependencies = Index(net10);
        var net11Dependencies = Index(net11);
        Assert(net10Dependencies.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(net11Dependencies.Keys),
            $"{id} must declare the same dependency IDs on net10.0 and net11.0.");
        foreach (var (dependencyId, net10Dependency) in net10Dependencies)
        {
            var version = net10Dependency.Attribute("version")?.Value ?? "";
            if (PackageManifest.PackageIds.Contains(dependencyId, StringComparer.OrdinalIgnoreCase))
            {
                Assert(version == expectedVersion,
                    $"{id}: {dependencyId} in net10.0 must use sibling version {expectedVersion}, found {version}.");
            }
            else
            {
                // These existing pins have independent release lines above the platform major.
                var independentPin = (dependencyId, version) is
                    ("Azure.Storage.Queues", "12.28.2") or
                    ("Azure.Storage.Blobs", "12.30.2") or
                    ("Newtonsoft.Json", "13.0.4");
                Assert(independentPin || MinimumMajor(version) is not >= 11,
                    $"{id}: {dependencyId} in net10.0 must not require 11.x or higher, found {version}.");
            }

            var net11Dependency = net11Dependencies[dependencyId];
            var eleven = ElevenLineVersion(dependencyId);
            if (eleven is null)
            {
                Assert(Attributes(net10Dependency, true) == Attributes(net11Dependency, true),
                    $"{id}: {dependencyId} must match across frameworks.");
                continue;
            }
            Assert(Attributes(net10Dependency, false) == Attributes(net11Dependency, false),
                $"{id}: {dependencyId} must declare the same assets across frameworks.");
            var ten = TenLineVersion(dependencyId);
            Assert(net10Dependency.Attribute("version")?.Value == ten,
                $"{id}: {dependencyId} in net10.0 must stay on the 10 line's {ten}.");
            Assert(net11Dependency.Attribute("version")?.Value == eleven,
                $"{id}: {dependencyId} in net11.0 must be {eleven}.");
        }
    }

    private static void ValidateResultBoxesRatchet(
        IReadOnlyDictionary<string, XDocument> nuspecs,
        IReadOnlyCollection<string>? allowedSubset)
    {
        Assert(ResultBoxesAllowedPackageIds.SequenceEqual(
                ResultBoxesAllowedPackageIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
            "ResultBoxesAllowedPackageIds must be distinct and in ordinal order.");
        Assert(ResultBoxesAllowedPackageIds.All(id => PackageManifest.PackageIds.Contains(id, StringComparer.Ordinal)),
            "ResultBoxesAllowedPackageIds must name only DCB packages.");
        // NuGet package IDs are case-insensitive and a nuspec keeps the csproj's spelling, so every
        // ID comparison below ignores case (a "resultboxes" or "sekiban.dcb.core" spelling must not evade the ratchet).
        var allowed = ResultBoxesAllowedPackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowedSubset is not null)
        {
            Assert(allowedSubset.All(allowed.Contains), "The ResultBoxes allowed subset may only narrow ResultBoxesAllowedPackageIds.");
            allowed = allowedSubset.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var tfm in new[] { "net10.0", "net11.0" })
        {
            var dependencies = nuspecs.ToDictionary(
                pair => pair.Key,
                pair => DependencyIdsInGroup(pair.Value, tfm),
                StringComparer.OrdinalIgnoreCase);
            var paths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            // Returns the dependency path to ResultBoxes ("A -> B -> ResultBoxes"), or null.
            string? PathToResultBoxes(string id, HashSet<string> visiting)
            {
                if (paths.TryGetValue(id, out var known)) return known;
                Assert(visiting.Add(id), $"Dependency cycle through {id} in {tfm}.");
                string? found = null;
                foreach (var dependency in dependencies[id])
                {
                    if (string.Equals(dependency, ResultBoxesPackageId, StringComparison.OrdinalIgnoreCase))
                    {
                        found = $"{id} -> {dependency}";
                        break;
                    }
                    if (dependencies.ContainsKey(dependency) && PathToResultBoxes(dependency, visiting) is { } inner)
                    {
                        found = $"{id} -> {inner}";
                        break;
                    }
                }
                visiting.Remove(id);
                paths[id] = found;
                return found;
            }

            foreach (var id in dependencies.Keys.Order(StringComparer.Ordinal))
            {
                var path = PathToResultBoxes(id, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                Assert(path is null || allowed.Contains(id),
                    $"{id} reaches {ResultBoxesPackageId} in {tfm} ({path}) but is outside the ResultBoxes allowed set; only the WithResult surface may depend on it.");
                Assert(path is not null || !allowed.Contains(id),
                    $"{id} no longer reaches {ResultBoxesPackageId} in {tfm}; remove it from ResultBoxesAllowedPackageIds in the same change.");
            }
        }
    }

    private static string[] DependencyIdsInGroup(XDocument document, string targetFramework) =>
        document.Descendants()
            .Where(element => element.Name.LocalName == "group" &&
                              element.Parent?.Name.LocalName == "dependencies" &&
                              string.Equals(element.Attribute("targetFramework")?.Value, targetFramework, StringComparison.OrdinalIgnoreCase))
            .SelectMany(group => group.Elements().Where(element => element.Name.LocalName == "dependency"))
            .Select(element => element.Attribute("id")?.Value ?? "")
            .Where(id => id.Length > 0)
            .ToArray();

    private static void ValidateDependency(XDocument document, string targetFramework, string id, string expectedVersion)
    {
        var group = document.Descendants()
            .Where(element => element.Name.LocalName == "group" &&
                              element.Parent?.Name.LocalName == "dependencies" &&
                              string.Equals(element.Attribute("targetFramework")?.Value, targetFramework, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert(group.Length == 1, $"Expected exactly one {targetFramework} dependency group for {id}.");
        var dependency = group[0].Descendants().SingleOrDefault(element =>
            element.Name.LocalName == "dependency" && element.Attribute("id")?.Value == id);
        Assert(dependency is not null, $"Missing {id} in {targetFramework} dependency group.");
        Assert(dependency!.Attribute("version")?.Value == expectedVersion,
            $"{id} in {targetFramework} must be {expectedVersion}.");
    }

    private static IEnumerable<string> DependencyIds(XDocument document) =>
        document.Descendants()
            .Where(element => element.Name.LocalName == "dependency")
            .Select(element => element.Attribute("id")?.Value)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!);

    private static bool IsAzureDependency(string id) =>
        id.StartsWith("Azure.", StringComparison.Ordinal) ||
        id.Contains("AzureStorage", StringComparison.Ordinal) ||
        id.Contains("AzureQueue", StringComparison.Ordinal);

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
