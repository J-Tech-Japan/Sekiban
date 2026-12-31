using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sekiban.Dcb.TemplateValidation;

internal static class Program
{
    private const string VersionProperty = "SekibanDcbVersion";
    private const string PropsFileName = "SekibanDcbTemplateVersion.props";
    private const string OrleansVersion = "10.4.2";
    private const string NonexistentPackageVersion = "999.999.999";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex DcbVersionMention = new(
        @"Sekiban\.Dcb[ \t]+(?<version>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-preview(?:0[1-9]|[1-9][0-9]))?)(?![0-9A-Za-z.+-])",
        RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly TemplateSpec[] Templates =
    [
        new("Sekiban.Dcb.Orleans", "sekiban-dcb-orleans", "SekibanDcbOrleans.slnx"),
        new("Sekiban.Dcb.Orleans.WithoutResult", "sekiban-dcb-orleans-withoutresult", "SekibanDcbOrleans.slnx"),
        new("Sekiban.Dcb.Orleans.WithoutResult.Aws", "sekiban-dcb-orleans-aws", "SekibanDcbOrleansAws.slnx"),
        new("Sekiban.Dcb.Orleans.Decider", "sekiban-dcb-decider", "SekibanDcbDecider.slnx"),
        new("Sekiban.Dcb.Orleans.Decider.Aws", "sekiban-dcb-decider-aws", "SekibanDcbDeciderAws.slnx")
    ];

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                throw new InvalidOperationException("A validator command is required.");
            }

            var options = ParseOptions(args.Skip(1));
            var expectedVersion = options.GetValueOrDefault("expected-version", string.Empty);
            if (string.IsNullOrEmpty(expectedVersion) && args[0] is
                "source" or "generated" or "package" or "package-mutate" or "authorities" or
                "docs" or "docs-currency" or "release-bodies" or "release-record" or "packages")
            {
                expectedVersion = options.TryGetValue("repo-root", out var versionRoot)
                    ? TemplateVersion.Read(versionRoot)
                    : throw new InvalidOperationException("Pass --expected-version or --repo-root to derive the five-authority version.");
            }

            switch (args[0])
            {
                case "source":
                    var repoRoot = Required(options, "repo-root");
                    OrleansVersionVerifier.Validate(
                        repoRoot,
                        options.GetValueOrDefault("orleans-version", OrleansVersion));
                    ValidateTemplateTree(
                        Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"),
                        expectedVersion,
                        requireAllTemplateRoots: true,
                        parentSentinel: null);
                    ValidateMaterializedViewSurface(
                        Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"),
                        repoRoot,
                        requireAllTemplateRoots: true);
                    ValidateStatusCompositionSurface(Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"));
                    ValidateCasAbsence(Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"));
                    ValidateNextJsCopies(Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"));
                    ValidateAzureCopies(Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates", "content"));
                    ValidateDocs(repoRoot, requireContributing: true, expectedVersion);
                    ValidateWorkflowSurface(repoRoot);
                    break;

                case "generated":
                    ValidateTemplateTree(
                        Required(options, "output"),
                        expectedVersion,
                        requireAllTemplateRoots: false,
                        options.GetValueOrDefault("parent-sentinel"));
                    break;

                case "package":
                    ValidatePackage(Required(options, "package"), expectedVersion);
                    break;

                case "package-mutate":
                    CreatePackageMutation(
                        Required(options, "source"),
                        Required(options, "destination"),
                        RequiredValue(options, "kind"),
                        expectedVersion);
                    break;

                case "authorities":
                    var authoritiesRoot = Required(options, "repo-root");
                    ValidateTemplateTree(
                        Path.Combine(authoritiesRoot, "templates", "Sekiban.Dcb.Templates", "content"),
                        expectedVersion,
                        requireAllTemplateRoots: true,
                        parentSentinel: null);
                    break;

                case "mv":
                    ValidateMaterializedViewSurface(
                        Required(options, "template-root"),
                        Required(options, "repo-root"),
                        requireAllTemplateRoots: false);
                    break;

                case "docs":
                    ValidateDocs(Required(options, "repo-root"), requireContributing: true, expectedVersion);
                    break;

                case "docs-currency":
                    ValidateTemplateDocsCurrency(Required(options, "repo-root"), expectedVersion);
                    break;

                case "release-bodies":
                    ReleaseBodyValidator.Validate(
                        Required(options, "repo-root"),
                        expectedVersion,
                        options.GetValueOrDefault("kind"));
                    break;

                case "workflow":
                    ValidateWorkflowSurface(Required(options, "repo-root"));
                    break;

                case "release-record":
                    ValidateReleaseRecordBundle(options, expectedVersion);
                    break;

                case "packages":
                    PackageArtifactValidator.Validate(Required(options, "directory"), expectedVersion,
                        options.TryGetValue("resultboxes-allowed-subset", out var resultBoxesSubset)
                            ? resultBoxesSubset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            : null);
                    break;

                case "orleans":
                    OrleansVersionVerifier.Validate(
                        Required(options, "repo-root"),
                        options.GetValueOrDefault("orleans-version", OrleansVersion));
                    break;

                case "mutate":
                    CreateMutation(
                        Required(options, "source"),
                        Required(options, "destination"),
                        RequiredValue(options, "kind"),
                        RequiredValue(options, "kind") == "currency"
                            ? RequiredValue(options, "stale-version")
                            : null);
                    break;

                default:
                    throw new InvalidOperationException($"Unknown validator command '{args[0]}'.");
            }

            Console.WriteLine($"Template validation '{args[0]}' passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Template validation failed: {exception.Message}");
            return 1;
        }
    }

    // Only the validated merged SHA crosses the record boundary. Clear stale output
    // before validation, then atomically rename a fresh file after all gates pass.
    private static void ValidateReleaseRecordBundle(Dictionary<string, string> options, string expectedVersion)
    {
        var output = Path.GetFullPath(RequiredValue(options, "merged-sha-output"));
        File.Delete(output);
        var sha = Schema3ReleaseRecordValidator.Validate(
            Required(options, "bundle"), Required(options, "manifest"),
            Required(options, "repo-root"), expectedVersion, RequiredValue(options, "state"),
            RequiredValue(options, "kind"), new GitHubReleaseApi());
        var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, sha + "\n");
            File.Move(temporary, output);
        }
        finally { File.Delete(temporary); }
        Console.WriteLine($"Wrote validated merged SHA to {output}.");
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> arguments)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var enumerator = arguments.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var option = enumerator.Current;
            if (!option.StartsWith("--", StringComparison.Ordinal) || !enumerator.MoveNext())
            {
                throw new InvalidOperationException($"Expected --name value, received '{option}'.");
            }

            result[option[2..]] = enumerator.Current;
        }

        return result;
    }

    private static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? Path.GetFullPath(value)
            : throw new InvalidOperationException($"--{name} is required.");

    private static string RequiredValue(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"--{name} is required.");

    private static void ValidateTemplateTree(
        string root,
        string expectedVersion,
        bool requireAllTemplateRoots,
        string? parentSentinel)
    {
        root = Path.GetFullPath(root);
        Assert(Directory.Exists(root), $"Template root does not exist: {root}");

        var authorities = requireAllTemplateRoots
            ? Templates.Select(template => Path.Combine(root, template.Root)).ToArray()
            : [root];

        foreach (var authorityRoot in authorities)
        {
            Assert(Directory.Exists(authorityRoot), $"Template authority root does not exist: {authorityRoot}");
            var propsPath = Path.Combine(authorityRoot, PropsFileName);
            Assert(File.Exists(propsPath), $"Missing explicit template authority: {propsPath}");
            Assert(ReadPropertyValue(propsPath, VersionProperty) == expectedVersion,
                $"{propsPath} must set {VersionProperty} to {expectedVersion}.");
            ValidationProcessSupport.ValidateTemplateBuildProps(authorityRoot);
        }

        var csprojPaths = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(HasDcbPackageReference)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert(csprojPaths.Length > 0, $"No Sekiban.Dcb package references were found under {root}.");

        var packageReferences = new List<(string Project, XElement Element)>();
        foreach (var csprojPath in csprojPaths)
        {
            var document = XDocument.Load(csprojPath, LoadOptions.PreserveWhitespace);
            var dcbReferences = DcbReferences(document).ToArray();
            Assert(dcbReferences.Length > 0, $"{csprojPath} was selected without a DCB package reference.");
            packageReferences.AddRange(dcbReferences.Select(reference => (csprojPath, reference)));

            var authorityRoot = GetAuthorityRoot(root, csprojPath, requireAllTemplateRoots);
            AssertImportsNearestAuthority(document, csprojPath, authorityRoot);
            foreach (var packageReference in dcbReferences)
            {
                var version = packageReference.Attribute("Version")?.Value;
                Assert(version == $"$({VersionProperty})",
                    $"{csprojPath} must evaluate DCB package '{packageReference.Attribute("Include")?.Value}' through $({VersionProperty}), not '{version ?? "a child Version element"}'.");
                Assert(!packageReference.Elements().Any(element => element.Name.LocalName == "Version"),
                    $"{csprojPath} must not use a child Version element for DCB packages.");
            }

            Assert(EvaluateProperty(csprojPath, VersionProperty, expectedVersion),
                $"MSBuild did not evaluate {VersionProperty}={expectedVersion} for {csprojPath}.");
        }

        if (parentSentinel is not null)
        {
            Assert(EvaluateProperty(csprojPaths[0], "ParentBuildSentinel", parentSentinel),
                $"The generated template blocked the parent {ValidationProcessSupport.DirectoryBuildPropsFileName} sentinel.");
        }

        if (!requireAllTemplateRoots)
        {
            return;
        }

        var distinctPackageIds = packageReferences
            .Select(reference => reference.Element.Attribute("Include")!.Value)
            .Distinct(StringComparer.Ordinal)
            .Count();
        Assert(csprojPaths.Length == 26, $"Migration baseline changed: expected 26 DCB-referencing csproj files, found {csprojPaths.Length}.");
        Assert(packageReferences.Count == 90, $"Migration baseline changed: expected 90 DCB package references, found {packageReferences.Count}.");
        Assert(distinctPackageIds == 18, $"Migration baseline changed: expected 18 DCB package IDs, found {distinctPackageIds}.");
    }

    private static void ValidatePackage(string packagePath, string expectedVersion)
    {
        packagePath = Path.GetFullPath(packagePath);
        Assert(File.Exists(packagePath), $"Package does not exist: {packagePath}");
        using var archive = ZipFile.OpenRead(packagePath);
        var entries = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)).ToArray();

        foreach (var entry in entries.Where(entry => entry.Name == ValidationProcessSupport.DirectoryBuildPropsFileName))
        {
            using var reader = new StreamReader(entry.Open());
            ValidationProcessSupport.ValidateTemplateBuildProps(entry.FullName, reader.ReadToEnd());
        }

        var readmeEntries = entries
            .Where(entry => string.Equals(entry.FullName.Replace('\\', '/'), "README.md", StringComparison.Ordinal))
            .ToArray();
        Assert(readmeEntries.Length == 1,
            "The packed template must carry exactly one root README.md.");
        ValidateDcbVersionPayload(ReadArchiveEntry(readmeEntries[0]), expectedVersion, "packed README.md");

        foreach (var template in Templates)
        {
            var propsEntry = entries.SingleOrDefault(entry =>
                entry.FullName.Replace('\\', '/').EndsWith($"content/{template.Root}/{PropsFileName}", StringComparison.Ordinal));
            Assert(propsEntry is not null, $"Packed template is missing {template.Root}/{PropsFileName}.");
            using var stream = propsEntry!.Open();
            var document = XDocument.Load(stream);
            Assert(document.Descendants().SingleOrDefault(element => element.Name.LocalName == VersionProperty)?.Value == expectedVersion,
                $"Packed {propsEntry.FullName} must set {VersionProperty}={expectedVersion}.");
        }

        var references = new List<XElement>();
        var csprojCount = 0;
        foreach (var entry in entries.Where(entry => entry.FullName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            var document = XDocument.Load(stream);
            var dcbReferences = DcbReferences(document).ToArray();
            if (dcbReferences.Length == 0)
            {
                continue;
            }

            csprojCount++;
            Assert(document.Descendants().Any(element =>
                    element.Name.LocalName == "Import" &&
                    element.Attribute("Project")?.Value.EndsWith(PropsFileName, StringComparison.Ordinal) == true),
                $"Packed {entry.FullName} does not import {PropsFileName}.");
            foreach (var packageReference in dcbReferences)
            {
                Assert(packageReference.Attribute("Version")?.Value == $"$({VersionProperty})",
                    $"Packed {entry.FullName} has a literal or wrong DCB package version.");
            }

            references.AddRange(dcbReferences);
        }

        Assert(csprojCount == 26, $"Packed migration baseline expected 26 DCB-referencing csproj files, found {csprojCount}.");
        Assert(references.Count == 90, $"Packed migration baseline expected 90 DCB references, found {references.Count}.");
        Assert(references.Select(reference => reference.Attribute("Include")!.Value).Distinct(StringComparer.Ordinal).Count() == 18,
            "Packed migration baseline expected 18 DCB package IDs.");
    }

    private static void ValidateMaterializedViewSurface(string templateRoot, string repoRoot, bool requireAllTemplateRoots)
    {
        var roots = requireAllTemplateRoots
            ? Templates.Select(template => Path.Combine(templateRoot, template.Root)).ToArray()
            : [templateRoot];

        foreach (var root in roots)
        {
            var programs = Directory.EnumerateFiles(root, "Program.cs", SearchOption.AllDirectories)
                .Where(path => path.Contains("ApiService", StringComparison.Ordinal))
                .ToArray();
            Assert(programs.Length == 1, $"Expected one ApiService Program.cs under {root}, found {programs.Length}.");
            var source = File.ReadAllText(programs[0]);
            Assert(!source.Contains("InitializationMode", StringComparison.Ordinal),
                $"{programs[0]} changes materialized-view initialization mode.");

            var conditional = source.IndexOf(
                "if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(\"DcbMaterializedViewPostgres\")))",
                StringComparison.Ordinal);
            var isDecider = Directory.EnumerateFiles(root, "MeetingRoomMvV1.cs", SearchOption.AllDirectories).Any();
            // Every template always runs the views, except the AWS template without the Decider.
            if (isDecider || !source.Contains("AddSekibanDcbDynamoDbWithAspire()", StringComparison.Ordinal))
            {
                Assert(conditional < 0, $"{programs[0]} must register the materialized views unconditionally.");
                string[] registrations =
                [
                    "AddSekibanDcbMaterializedView(", "AddMaterializedView<ClassRoomEnrollmentMvV1>()", "AddSekibanDcbMaterializedViewOrleans()"
                ];
                string[] deciderRegistrations = ["AddMaterializedView<MeetingRoomMvV1>()", "AddMaterializedView<UserDirectoryMvV1>()"];
                foreach (var registration in isDecider ? [.. registrations, .. deciderRegistrations] : registrations)
                {
                    Assert(CountRegistrations(registration) == 1,
                        $"{programs[0]} must register {registration} exactly once and unconditionally.");
                }

                // The source of an Azure template has both databases of --ViewDatabase, a generated project has one.
                var databases = source.Contains("//#if (sqlserver)", StringComparison.Ordinal) ? 2 : 1;
                var postgres = CountRegistrations("AddSekibanDcbMaterializedViewPostgres(");
                var sqlServer = CountRegistrations("AddSekibanDcbMaterializedViewSqlServer(");
                Assert(postgres <= 1 && sqlServer <= 1 && postgres + sqlServer == databases,
                    $"{programs[0]} must register the views in {databases} database(s), found {postgres} PostgreSQL and {sqlServer} SQL Server.");
                Assert(CountRegistrations("AddSekibanDcbUnsafeWindowMv<") == postgres &&
                       CountRegistrations("AddSekibanDcbUnsafeWindowMvSqlServer<") == sqlServer,
                    $"{programs[0]} must keep the unsafe-window view in the same database as the other views.");
                continue;

                // At the start of a line: a registration inside an "if" is indented.
                int CountRegistrations(string registration) => CountOccurrences(source, "\nbuilder.Services." + registration);
            }

            Assert(conditional >= 0, $"{programs[0]} must conditionally register the Postgres materialized-view pieces.");
            var branchOpen = source.IndexOf('{', conditional);
            var branchClose = FindMatchingBrace(source, branchOpen);
            var branch = source[branchOpen..(branchClose + 1)];

            Assert(source.IndexOf("AddSekibanDcbMaterializedView(", StringComparison.Ordinal) < conditional,
                $"{programs[0]} must register AddSekibanDcbMaterializedView unconditionally.");
            Assert(source.IndexOf("AddMaterializedView<ClassRoomEnrollmentMvV1>", StringComparison.Ordinal) < conditional,
                $"{programs[0]} must register AddMaterializedView<ClassRoomEnrollmentMvV1> unconditionally.");
            Assert(branch.Contains("AddSekibanDcbMaterializedViewPostgres(", StringComparison.Ordinal),
                $"{programs[0]} is missing the conditional Postgres materialized-view registration.");
            Assert(branch.Contains("AddSekibanDcbMaterializedViewOrleans()", StringComparison.Ordinal),
                $"{programs[0]} is missing the conditional Orleans materialized-view registration.");
            Assert(branch.Contains("AddSekibanDcbUnsafeWindowMv<", StringComparison.Ordinal),
                $"{programs[0]} is missing the conditional unsafe-window materialized-view registration.");
        }

        var allTemplateSources = Directory.EnumerateFiles(templateRoot, "*.cs", SearchOption.AllDirectories);
        Assert(!allTemplateSources.Any(path => File.ReadAllText(path).Contains("InitializationMode", StringComparison.Ordinal)),
            "A DCB template changes the materialized-view initialization mode.");
        var mvOptions = Path.Combine(repoRoot, "dcb", "src", "Sekiban.Dcb.MaterializedView", "MvOptions.cs");
        Assert(File.Exists(mvOptions) && File.ReadAllText(mvOptions).Contains("= MvInitializationMode.CreateOrEnsure;", StringComparison.Ordinal),
            "MvOptions must retain CreateOrEnsure as the library default.");
    }

    private static void ValidateStatusCompositionSurface(string templateRoot)
    {
        foreach (var template in Templates)
        {
            var program = Directory.EnumerateFiles(Path.Combine(templateRoot, template.Root), "Program.cs", SearchOption.AllDirectories)
                .Single(path => path.Contains("ApiService", StringComparison.Ordinal));
            var source = File.ReadAllText(program);
            Assert(!source.Contains("AddSekibanDcbProjectionStatusReader", StringComparison.Ordinal),
                $"{program} must rely on provider composition instead of direct status-reader registration.");

            if (template.Root.EndsWith("Aws", StringComparison.Ordinal))
            {
                Assert(CountOccurrences(source, "AddSekibanDcbDynamoDbWithAspire()") == 1,
                    $"{program} must use the DynamoDB provider extension exactly once.");
            }
            else
            {
                Assert(CountOccurrences(source, "AddSekibanDcbCosmosDbWithAspire(") == 1,
                    $"{program} must use the Cosmos provider extension exactly once.");
                Assert(CountOccurrences(source, "AddSekibanDcbSqlite(") == 1,
                    $"{program} must use the SQLite provider extension exactly once.");
                Assert(CountOccurrences(source, "AddSekibanDcbPostgresWithAspire()") == 1,
                    $"{program} must use the PostgreSQL provider extension exactly once.");
            }
        }
    }

    /// <summary>
    ///     A generated project must be complete, so every template has its own copy of the Next.js application. This keeps
    ///     the copies equal: the whole application in the templates without the Decider, and the shared part in all five.
    /// </summary>
    private static void ValidateNextJsCopies(string templateRoot)
    {
        string[] sharedWithDecider =
        [
            "src/components/ui/", "src/lib/", ".gitignore", "next.config.ts", "postcss.config.mjs", "tailwind.config.ts",
            "tsconfig.json"
        ];

        var copies = Templates.ToDictionary(template => template.Root, template => ReadNextJsApplication(Path.Combine(templateRoot, template.Root)));
        var (referenceRoot, reference) = copies.First(copy => !copy.Key.Contains("Decider", StringComparison.Ordinal));

        foreach (var (root, files) in copies)
        {
            Func<string, bool> isCompared = root.Contains("Decider", StringComparison.Ordinal)
                ? path => sharedWithDecider.Any(shared => shared.EndsWith('/') ? path.StartsWith(shared, StringComparison.Ordinal) : path == shared)
                : _ => true;
            var expected = reference.Where(file => isCompared(file.Key)).ToDictionary();
            var actual = files.Where(file => isCompared(file.Key)).ToDictionary();
            var different = expected.Keys.Union(actual.Keys)
                .Where(path => expected.GetValueOrDefault(path) != actual.GetValueOrDefault(path))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert(expected.Count > 0 && different.Length == 0,
                $"The Next.js applications of {referenceRoot} and {root} must be equal. Different: {string.Join(", ", different)}.");
        }
    }

    /// <summary>
    ///     The Azure templates have the same storage, stream and deployment code. The AWS templates have none of it.
    /// </summary>
    private static void ValidateAzureCopies(string templateRoot)
    {
        string[] shared =
        [
            "AppHost/AzureDeployment.cs", "AppHost/CosmosContainers.cs", "AppHost/Stack.cs", "ApiService/SiloEndpoints.cs",
            "ApiService/SiloStorage.cs", "ApiService/SqlServerDatabase.cs", "ApiService/SqlServerDate.cs"
        ];

        var roots = Templates.Select(template => template.Root).Where(root => !root.EndsWith(".Aws", StringComparison.Ordinal)).ToArray();
        Assert(roots.Length == 3, $"Expected three Azure templates, found: {string.Join(", ", roots)}.");
        foreach (var file in shared)
        {
            var different = roots.Where(root => Read(root, file) != Read(roots[0], file)).ToArray();
            Assert(different.Length == 0, $"{file} must be equal to the one of {roots[0]}. Different: {string.Join(", ", different)}.");
        }

        foreach (var file in roots.SelectMany(root => Directory.EnumerateFiles(Path.Combine(templateRoot, root), "*.cs", SearchOption.AllDirectories)))
        {
            Assert(!File.ReadAllText(file).Contains("DcbOrleansQueue", StringComparison.Ordinal), $"{file} has the removed stream provider.");
        }

        string Read(string root, string file)
        {
            var parts = file.Split('/');
            var project = Directory.EnumerateDirectories(Path.Combine(templateRoot, root), "*." + parts[0]).Single();
            var prefix = Path.GetFileName(project)[..^(parts[0].Length + 1)];
            return File.ReadAllText(Path.Combine(project, parts[1]))
                .Replace(prefix, "ProjectName", StringComparison.Ordinal)
                .ReplaceLineEndings("\n");
        }
    }

    private static Dictionary<string, string> ReadNextJsApplication(string templateRoot)
    {
        var application = Directory.EnumerateDirectories(templateRoot, "*.WebNext").Single();
        var projectName = Path.GetFileNameWithoutExtension(application);
        string[] generated = ["node_modules/", ".next/", "next-env.d.ts", "package-lock.json"];
        return Directory.EnumerateFiles(application, "*", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetRelativePath(application, path).Replace('\\', '/'), Path: path))
            // Only the AWS templates build the image with a Dockerfile of their own.
            .Where(file => file.Name != "Dockerfile" && !generated.Any(name => file.Name.StartsWith(name, StringComparison.Ordinal)))
            .ToDictionary(
                file => file.Name,
                file => File.ReadAllText(file.Path).Replace(projectName, "ProjectName", StringComparison.Ordinal).ReplaceLineEndings("\n"));
    }

    private static void ValidateCasAbsence(string templateRoot)
    {
        var forbidden = new[]
        {
            "EnsureExpectedTagPositionEnforcementEnabledAsync",
            "TagHeadEnablementEpochs",
            "CommandExecutionOptions.ExpectedTagPositions",
            "CommitSerializableEventsWithExpectedTagPositionsAsync",
            "WriteSerializableEventsWithExpectedTagPositionsAsync"
        };

        foreach (var path in Directory.EnumerateFiles(templateRoot, "*", SearchOption.AllDirectories)
                     .Where(path => Path.GetExtension(path) is ".cs" or ".csproj" or ".sql" or ".json"))
        {
            var source = File.ReadAllText(path);
            foreach (var token in forbidden)
            {
                Assert(!source.Contains(token, StringComparison.Ordinal),
                    $"Template automatic CAS enablement/write usage is out of scope: {token} in {path}.");
            }
        }
    }

    private static void ValidateDocs(string repoRoot, bool requireContributing, string expectedVersion)
    {
        var requiredMarkers = new[]
        {
            Path.Combine(repoRoot, "docs", "dcb_llm", "20_materialized_view.md"),
            Path.Combine(repoRoot, "docs", "dcb_llm_ja", "20_materialized_view.md"),
            Path.Combine(repoRoot, "docs", "dcb_llm", "11_storage_providers.md"),
            Path.Combine(repoRoot, "docs", "dcb_llm_ja", "11_storage_providers.md")
        };
        foreach (var path in requiredMarkers)
        {
            Assert(File.Exists(path), $"Required documentation file is missing: {path}");
        }

        var materializedEn = File.ReadAllText(requiredMarkers[0]);
        var materializedJa = File.ReadAllText(requiredMarkers[1]);
        var storageEn = File.ReadAllText(requiredMarkers[2]);
        var storageJa = File.ReadAllText(requiredMarkers[3]);
        Assert(materializedEn.Contains("<!-- sek-g44:mv-production-guidance -->", StringComparison.Ordinal) &&
               materializedEn.Contains("CreateOrEnsure", StringComparison.Ordinal) &&
               materializedEn.Contains("pre-provisioned", StringComparison.OrdinalIgnoreCase),
            "English materialized-view production guidance is incomplete.");
        Assert(materializedJa.Contains("<!-- sek-g44:mv-production-guidance -->", StringComparison.Ordinal) &&
               materializedJa.Contains("CreateOrEnsure", StringComparison.Ordinal) &&
               materializedJa.Contains("事前", StringComparison.Ordinal),
            "Japanese materialized-view production guidance is incomplete.");
        Assert(storageEn.Contains("<!-- sek-g44:cas-non-default -->", StringComparison.Ordinal) &&
               storageEn.Contains("ExpectedTagPositions", StringComparison.Ordinal) &&
               storageEn.Contains("not enabled automatically", StringComparison.OrdinalIgnoreCase),
            "English CAS non-default guidance is incomplete.");
        Assert(storageJa.Contains("<!-- sek-g44:cas-non-default -->", StringComparison.Ordinal) &&
               storageJa.Contains("ExpectedTagPositions", StringComparison.Ordinal) &&
               storageJa.Contains("自動", StringComparison.Ordinal),
            "Japanese CAS non-default guidance is incomplete.");

        var azureQueueGuidanceMarkers = new[]
        {
            "AddOrleansAzureQueueStreamMessagePolicy",
            "AddSekibanDcbOrleansAzureQueueStreamMessageSizeGate",
            "NonStrict",
            "Strict",
            "stream-message",
            "Destination",
            "49,152",
            "65,536",
            "49,156",
            "65,544"
        };
        foreach (var marker in azureQueueGuidanceMarkers)
        {
            Assert(storageEn.Contains(marker, StringComparison.Ordinal),
                $"English Azure Queue V2 guidance is missing '{marker}'.");
            Assert(storageJa.Contains(marker, StringComparison.Ordinal),
                $"Japanese Azure Queue V2 guidance is missing '{marker}'.");
        }

        if (requireContributing)
        {
            var contributing = Path.Combine(repoRoot, "CONTRIBUTING.md");
            Assert(File.Exists(contributing) &&
                   File.ReadAllText(contributing).Contains("<!-- sek-g44:two-stage-template-release -->", StringComparison.Ordinal) &&
                   File.ReadAllText(contributing).Contains("outside the EN/JA documentation parity gate", StringComparison.Ordinal),
                   "CONTRIBUTING.md must document the two-stage DCB/template release protocol.");
        }

        ReleaseBodyValidator.Validate(repoRoot, expectedVersion, bodyKind: null);
    }

    private static void ValidateTemplateDocsCurrency(string repoRoot, string expectedVersion)
    {
        var templateRoot = Path.Combine(repoRoot, "templates", "Sekiban.Dcb.Templates");
        Assert(Directory.Exists(templateRoot), $"DCB template root does not exist: {templateRoot}");

        var markdownPaths = Directory.EnumerateFiles(templateRoot, "*.md", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert(markdownPaths.Length > 0, $"No Markdown files were found under {templateRoot}.");

        var authorityVersions = Templates
            .Select(template => Path.Combine(templateRoot, "content", template.Root, PropsFileName))
            .Select(path => (Path: path, Version: ReadPropertyValue(path, VersionProperty)))
            .ToArray();
        Assert(authorityVersions.All(authority => authority.Version is not null),
            "Every DCB template authority must declare SekibanDcbVersion before docs currency is validated.");
        Assert(authorityVersions.Select(authority => authority.Version).Distinct(StringComparer.Ordinal).Count() == 1,
            "All five DCB template authorities must agree before docs currency is validated.");
        var authorityVersion = authorityVersions[0].Version!;
        Assert(authorityVersion == expectedVersion,
            $"The five DCB template authorities must equal {expectedVersion}, found {authorityVersion}.");

        var mentions = markdownPaths
            .SelectMany(path => FindDcbVersionMentions(File.ReadAllText(path), path))
            .ToArray();
        Assert(mentions.Length == 1,
            $"Expected exactly one whole-token Sekiban.Dcb version mention under {templateRoot}, found {mentions.Length}.");
        Assert(mentions[0].Version == authorityVersion,
            $"The sole template Markdown Sekiban.Dcb version must be {authorityVersion}, found {mentions[0].Version} in {mentions[0].Source}.");

        var rootReadme = Path.Combine(templateRoot, "README.md");
        Assert(File.Exists(rootReadme), $"The template root README is missing: {rootReadme}");
        ValidateDcbVersionPayload(File.ReadAllText(rootReadme), authorityVersion, rootReadme);
    }

    private static void ValidateDcbVersionPayload(string content, string expectedVersion, string source)
    {
        Assert(content.Contains($"Sekiban.Dcb {expectedVersion}", StringComparison.Ordinal),
            $"{source} must contain the required payload 'Sekiban.Dcb {expectedVersion}'.");

        var mentions = FindDcbVersionMentions(content, source).ToArray();
        Assert(mentions.Length == 1,
            $"{source} must contain exactly one whole-token Sekiban.Dcb version mention, found {mentions.Length}.");
        Assert(mentions[0].Version == expectedVersion,
            $"{source} must state Sekiban.Dcb {expectedVersion}, found {mentions[0].Version}.");
    }

    private static IEnumerable<DcbVersionMatch> FindDcbVersionMentions(string content, string source) =>
        DcbVersionMention.Matches(content)
            .Cast<Match>()
            .Select(match => new DcbVersionMatch(source, match.Groups["version"].Value));

    private static string ReadArchiveEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static void ValidateWorkflowSurface(string repoRoot)
    {
        var workflowRoot = Path.Combine(repoRoot, ".github", "workflows");
        var validationWorkflow = Path.Combine(workflowRoot, "dcb_template_validation.yml");
        var dcbTestWorkflow = Path.Combine(workflowRoot, "run_test_dcb.yml");
        var dcbPackageWorkflow = Path.Combine(workflowRoot, "packagesDcb.yml");
        var azureQueueConsumerWorkflow = Path.Combine(
            workflowRoot,
            "dcb_azure_queue_packaged_consumer.yml");
        var publishWorkflow = Path.Combine(workflowRoot, "packagesDcbTemplate.yml");
        var stageCheckWorkflow = Path.Combine(workflowRoot, "dcb_release_record_check.yml");
        var workflowHarnessScript = Path.Combine(
            repoRoot,
            "dcb",
            "tests",
            "Sekiban.Dcb.TemplateValidation",
            "run-workflow-harness.sh");
        var libraryPackDeterminismScript = Path.Combine(
            repoRoot,
            "dcb",
            "tests",
            "Sekiban.Dcb.TemplateValidation",
            "run-library-pack-determinism.sh");
        var packagedConsumerScript = Path.Combine(
            repoRoot,
            "dcb",
            "tests",
            "Sekiban.Dcb.TemplateValidation",
            "run-packaged-consumer.sh");
        var azureQueueConsumerScript = Path.Combine(
            repoRoot,
            "dcb",
            "tests",
            "Sekiban.Dcb.Orleans.Tests",
            "run-packaged-consumer.sh");
        var hostRecordReader = Path.Combine(
            repoRoot,
            "dcb",
            "tests",
            "Sekiban.Dcb.TemplateValidation",
            "read-host-release-record.sh");
        Assert(File.Exists(validationWorkflow), "The DCB template validation workflow is missing.");
        Assert(File.Exists(dcbTestWorkflow), "The DCB test workflow is missing.");
        Assert(File.Exists(dcbPackageWorkflow), "The DCB package workflow is missing.");
        Assert(File.Exists(azureQueueConsumerWorkflow), "The Azure Queue PR packaged-consumer workflow is missing.");
        Assert(File.Exists(publishWorkflow), "The DCB template publish workflow is missing.");
        var publicWorkflow = File.ReadAllText(Path.Combine(workflowRoot, "dcb_template_validation.yml"));
        Assert(publicWorkflow.Contains("public_libraries:", StringComparison.Ordinal) &&
               publicWorkflow.Contains("default: false", StringComparison.Ordinal) &&
               publicWorkflow.Contains("  public-library-applicability:", StringComparison.Ordinal) &&
               publicWorkflow.Contains("GH_TOKEN: ${{ github.token }}", StringComparison.Ordinal) &&
               !publicWorkflow.Contains("continue-on-error", StringComparison.Ordinal),
            "Public applicability must be a separate read-only workflow-token job with dispatch default off.");
        var publicJob = publicWorkflow.Split("  published-library-consumer:")[1].Split("  packaged-consumer:")[0];
        Assert(publicJob.Contains("    if: needs.public-library-applicability.outputs.applicable == 'true'", StringComparison.Ordinal) &&
               publicJob.Contains("name: Published-library template consumer", StringComparison.Ordinal) &&
               publicJob.Contains("run-packaged-consumer.sh", StringComparison.Ordinal) &&
               !publicJob.Contains("      if:", StringComparison.Ordinal) && !publicJob.Contains("--feed", StringComparison.Ordinal) &&
               !publicJob.Contains("continue-on-error", StringComparison.Ordinal),
            "Published-library evidence requires a conditioned job with an unconditional nuget.org consumer.");
        foreach (var releaseWorkflow in new[] { dcbPackageWorkflow, publishWorkflow })
        {
            var release = File.ReadAllText(releaseWorkflow).Split("uses: softprops/action-gh-release@")[1].Split("  trusted-publishing-check:")[0];
            Assert(release.Contains("          prerelease: ${{ contains(github.ref_name, '-preview') }}\n", StringComparison.Ordinal),
                "Release prerelease input must use the preview expression.");
            Assert(release.Contains("          make_latest: ${{ contains(github.ref_name, '-preview') && 'false' || 'true' }}\n", StringComparison.Ordinal),
                "Release make_latest input must use the preview expression.");
        }
        Assert(File.Exists(stageCheckWorkflow), "The DCB release record stage-check workflow is missing.");
        Assert(File.Exists(workflowHarnessScript), "The workflow harness script is missing.");
        Assert(File.Exists(libraryPackDeterminismScript), "The library pack determinism script is missing.");
        Assert(File.Exists(packagedConsumerScript), "The DCB packaged-consumer script is missing.");
        Assert(File.Exists(azureQueueConsumerScript), "The Azure Queue packaged-consumer script is missing.");
        Assert(File.Exists(hostRecordReader), "The immutable host release-record reader is missing.");
        var hostRecordReaderText = File.ReadAllText(hostRecordReader);
        Assert(hostRecordReaderText.Contains("J-Tech-Japan/SekibanIntentHost", StringComparison.Ordinal) &&
               !hostRecordReaderText.Contains("J-Tech-Japan/Sekiban-Design", StringComparison.Ordinal) &&
               !hostRecordReaderText.Contains("SEKIBAN_RELEASE_RECORD_REPOSITORY", StringComparison.Ordinal) &&
               hostRecordReaderText.Contains("--output-dir", StringComparison.Ordinal) &&
               hostRecordReaderText.Contains("--manifest", StringComparison.Ordinal) &&
               !hostRecordReaderText.Contains("--output)", StringComparison.Ordinal),
            "The host release-record reader must target the private canonical host without a repository override.");
        var validation = File.ReadAllText(validationWorkflow);
        var dcbTest = File.ReadAllText(dcbTestWorkflow);
        var dcbPackage = File.ReadAllText(dcbPackageWorkflow);
        var azureQueueConsumer = File.ReadAllText(azureQueueConsumerWorkflow);
        var publish = File.ReadAllText(publishWorkflow);
        var dcbPackageSteps = ReadNamedWorkflowSteps(dcbPackage);
        Assert(dcbTest.Contains(
                "dcb/tests/Sekiban.Dcb.TemplateValidation/**",
                StringComparison.Ordinal),
            "The DCB test workflow must rerun when template-verifier sources or fixtures change.");
        Assert(dcbTest.Contains(
                "dcb/src/Sekiban.Dcb.Orleans.AzureQueue/**",
                StringComparison.Ordinal),
            "The DCB test workflow must rerun when the Azure Queue V2 size-gate package changes.");
        Assert(dcbPackage.Contains(
                "dotnet pack dcb/src/Sekiban.Dcb.Orleans.AzureQueue/Sekiban.Dcb.Orleans.AzureQueue.csproj",
                StringComparison.Ordinal),
            "The DCB package workflow must pack the Azure Queue V2 size-gate package.");
        Assert(dcbPackage.Contains(
                "dcb/tests/Sekiban.Dcb.Orleans.Tests/run-packaged-consumer.sh",
                StringComparison.Ordinal),
            "The DCB package workflow must run the isolated Azure Queue packaged consumer.");
        Assert(dcbPackage.Contains(
                "validate-release-tags.sh \\\n            --check-package-manifest",
                StringComparison.Ordinal),
            "The DCB package workflow must validate the exact source package manifest before packing.");
        Assert(dcbPackage.Contains("docs/releases/dcb-v${VERSION}-library.en.md", StringComparison.Ordinal) &&
               dcbPackage.Contains("docs/releases/dcb-v${VERSION}-library.ja.md", StringComparison.Ordinal),
            "The DCB package workflow must require both reviewed library release bodies.");
        Assert(dcbPackage.Contains("release-bodies --repo-root", StringComparison.Ordinal) &&
               dcbPackage.Contains("--kind library", StringComparison.Ordinal),
            "The DCB package workflow must invoke the bilingual library body validator before push.");
        Assert(dcbPackage.Contains("packages --directory", StringComparison.Ordinal) &&
               dcbPackage.Contains("Inspect exact package set and dependency groups before push", StringComparison.Ordinal),
            "The DCB package workflow must inspect the exact package set and dependency groups before push.");
        var libraryPush = RequireNamedStep(dcbPackageSteps, "Push to NuGet.org");
        var libraryVisibility = RequireNamedStep(dcbPackageSteps, "Wait for exact public library visibility");
        var libraryRelease = RequireNamedStep(dcbPackageSteps, "Create GitHub Release");
        Assert(dcbPackage.Contains("body_path: out/library-release-body.md", StringComparison.Ordinal) &&
               dcbPackage.Contains("draft: false", StringComparison.Ordinal),
            "The library release must use the reviewed bilingual body and be explicitly non-draft.");
        Assert(libraryPush.Ordinal < libraryVisibility.Ordinal && libraryVisibility.Ordinal < libraryRelease.Ordinal,
            "The library workflow must wait for exact public visibility before creating its release.");
        Assert(azureQueueConsumer.Contains("pull_request:", StringComparison.Ordinal),
            "The Azure Queue packaged-consumer workflow must run for pull requests.");
        Assert(azureQueueConsumer.Contains("workflow_dispatch:", StringComparison.Ordinal),
            "The Azure Queue packaged-consumer workflow must support explicit review execution.");
        Assert(azureQueueConsumer.Contains(
                "dcb/tests/Sekiban.Dcb.Orleans.Tests/run-packaged-consumer.sh",
                StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must execute the isolated consumer script.");
        Assert(azureQueueConsumer.Contains("-p:GenerateSBOM=false", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must use a disposable local-feed pack.");
        Assert(azureQueueConsumer.Contains("--no-build", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must validate the already-built packages.");
        Assert(azureQueueConsumer.Contains(
                "dotnet restore dcb/tests/Sekiban.Dcb.TemplateValidation/Sekiban.Dcb.TemplateValidation.csproj",
                StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must restore TemplateValidation on a clean runner.");
        Assert(azureQueueConsumer.Contains(
                "dotnet build dcb/tests/Sekiban.Dcb.TemplateValidation/Sekiban.Dcb.TemplateValidation.csproj -c Release --no-restore",
                StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must build TemplateValidation before --no-restore validation.");
        Assert(azureQueueConsumer.Contains(
                "dotnet run --project dcb/tests/Sekiban.Dcb.TemplateValidation/Sekiban.Dcb.TemplateValidation.csproj -c Release --no-build --no-restore -- workflow",
                StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must execute the built validator without a clean-runner asset gap.");
        Assert(azureQueueConsumer.Contains("--feed \"$GITHUB_WORKSPACE/out\"", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must pass its local feed to the consumer.");
        Assert(azureQueueConsumer.Contains("10.0.2-pr.${{ github.run_id }}", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must use an isolated review-only package version.");
        Assert(!azureQueueConsumer.Contains("nuget push", StringComparison.Ordinal) &&
               !azureQueueConsumer.Contains("action-gh-release", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must not publish or release packages.");
        Assert(azureQueueConsumer.Contains("SEKIBAN_G76_FORCE_CONSUMER_THROW=1", StringComparison.Ordinal) &&
               azureQueueConsumer.Contains("unconditional consumer-throw probe", StringComparison.Ordinal),
            "The Azure Queue pull-request workflow must prove that a consumer runtime failure is propagated.");
        Assert(validation.Contains("dcb/tests/Sekiban.Dcb.TemplateValidation/pack-local-dcb.sh", StringComparison.Ordinal) &&
               validation.Contains("dcb-local-feed", StringComparison.Ordinal) &&
               validation.Contains("--feed \"$GITHUB_WORKSPACE/dcb-local-feed\"", StringComparison.Ordinal),
            "The template validation workflow must run consumers against an isolated local 26-package DCB feed.");
        Assert(validation.Contains("dcb/src/**", StringComparison.Ordinal),
            "The template validation workflow must rerun when DCB package sources change.");

        var effectivePackableProjects = Directory.EnumerateFiles(
                Path.Combine(repoRoot, "dcb", "src"),
                "*.csproj",
                SearchOption.AllDirectories)
            .Where(IsEffectivelyPackable)
            .Select(path => ToRepoPath(repoRoot, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var manifestProjects = ExtractPackManifest(dcbPackage);
        var pullRequestManifestProjects = ExtractPackManifest(azureQueueConsumer);
        Assert(effectivePackableProjects.SequenceEqual(manifestProjects, StringComparer.Ordinal),
            "The DCB package manifest must exactly match effective packable dcb/src projects.");
        Assert(effectivePackableProjects.SequenceEqual(pullRequestManifestProjects, StringComparer.Ordinal),
            "The Azure Queue pull-request workflow must pack the exact effective DCB packable project set.");

        foreach (var required in new[]
                 {
                     "pull_request:",
                     "workflow_dispatch:",
                     "schedule:",
                     "templates/Sekiban.Dcb.Templates/**",
                     "dcb/tests/Sekiban.Dcb.TemplateValidation/**",
                     "dcb/tests/Sekiban.Dcb.Postgres.Tests/run-packaged-consumer.sh",
                     ".github/workflows/dcb_template_validation.yml",
                     ".github/workflows/packagesDcbTemplate.yml",
                     ".github/workflows/dcb_release_record_check.yml",
                     "validate-release-tags.sh --check-drift",
                     "run-workflow-harness.sh",
                     "run-library-pack-determinism.sh"
                 })
        {
            Assert(validation.Contains(required, StringComparison.Ordinal),
                $"The validation workflow must include '{required}'.");
        }

        Assert(validation.Contains("if: github.event_name == 'schedule'", StringComparison.Ordinal) &&
               !validation.Contains("if: github.event_name != 'pull_request'", StringComparison.Ordinal),
            "The currency-drift job must be schedule-only.");
        Assert(File.ReadAllText(libraryPackDeterminismScript).Contains(
                "LIBRARY PACK DETERMINISM: 26/26 equal",
                StringComparison.Ordinal),
            "The library pack determinism script must print the fixed determinism line.");
        Assert(!validation.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal) &&
               !validation.Contains("environment: dcb-release", StringComparison.Ordinal),
            "PR-triggered template validation must neither read the release-record token nor declare dcb-release.");

        RequireStepWithRun(
            ReadNamedWorkflowSteps(validation.Split("  packaged-consumer:")[1].Split("  production-pack-first:")[0]),
            "dcb/tests/Sekiban.Dcb.TemplateValidation/run-packaged-consumer.sh",
            "The PR validation workflow must run the packaged-consumer path.");
        ValidatePublishWorkflow(dcbPackage, publish);
        ValidateStageCheckWorkflow(repoRoot);
        ValidateTokenEnvironments(repoRoot);

        ValidateConsumerScripts(repoRoot, packagedConsumerScript, azureQueueConsumerScript);
    }

    private static string[] ExtractPackManifest(string workflow) =>
        Regex.Matches(
                workflow,
                @"dotnet\s+pack\s+(?<project>dcb/src/[^\s""']+\.csproj)",
                RegexOptions.CultureInvariant,
                RegexTimeout)
            .Cast<Match>()
            .Select(match => match.Groups["project"].Value.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private static void ValidatePublishWorkflow(string dcbPackage, string publish)
    {
        ValidateTrustedPublishing(dcbPackage, "Push to NuGet.org", "Enforce library live guard before push");
        ValidateTrustedPublishing(publish, "Push Template", "Enforce template live guard before push");
        dcbPackage = RequireWorkflowJob(dcbPackage, "build");
        publish = RequireWorkflowJob(publish, "build");
        var dcbPackageSteps = ReadNamedWorkflowSteps(dcbPackage);
        Assert(dcbPackage.Contains("environment: dcb-release", StringComparison.Ordinal),
            "The library workflow job must declare environment: dcb-release.");
        Assert(dcbPackage.Contains("fetch-depth: 0", StringComparison.Ordinal) && publish.Contains("fetch-depth: 0", StringComparison.Ordinal),
            "Both tag workflows must fetch full ancestry including origin/main.");
        Assert(!dcbPackage.Contains("base64 --decode", StringComparison.Ordinal) &&
               !dcbPackage.Contains("jq -r '.content'", StringComparison.Ordinal),
            "The library workflow must not decode pointer or payload bytes.");
        var libraryTrigger = RequireNamedStep(dcbPackageSteps, "Export triggering library tag object id");
        var libraryRecord = RequireNamedStep(dcbPackageSteps, "Read immutable host-owned release record");
        var libraryRecordValidation = RequireNamedStep(dcbPackageSteps, "Validate canonical prepared release state before pack");
        var libraryLiveGuard = RequireNamedStep(dcbPackageSteps, "Enforce library live guard before push");
        var libraryPush = RequireNamedStep(dcbPackageSteps, "Push to NuGet.org");
        var libraryVisibility = RequireNamedStep(dcbPackageSteps, "Wait for exact public library visibility");
        var libraryEquality = RequireNamedStep(dcbPackageSteps, "Prove public library packages match local pack");
        var libraryRelease = RequireNamedStep(dcbPackageSteps, "Create GitHub Release");
        Assert(libraryTrigger.Body.Contains("github.event.after", StringComparison.Ordinal) &&
               libraryTrigger.Body.Contains("EVENT_AFTER", StringComparison.Ordinal) &&
               libraryTrigger.Body.Contains("TRIGGER_TAG_OBJECT_ID", StringComparison.Ordinal),
            "The library workflow must export github.event.after as TRIGGER_TAG_OBJECT_ID on every attempt.");
        Assert(libraryRecord.Body.Contains("read-host-release-record.sh", StringComparison.Ordinal) &&
               libraryRecord.Body.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal) &&
               libraryRecord.Body.Contains("SEKIBAN_RELEASE_RECORD_REF", StringComparison.Ordinal) &&
               !libraryRecord.Body.Contains("github.token", StringComparison.Ordinal) &&
               libraryRecord.Body.Contains("--state prepared", StringComparison.Ordinal),
            "The library workflow must read the immutable host record at prepared.");
        Assert(libraryRecord.Body.Contains("--output-dir", StringComparison.Ordinal) &&
               libraryRecord.Body.Contains("--manifest", StringComparison.Ordinal),
            "The library workflow must consume the single-record bundle/manifest reader boundary.");
        Assert(libraryRecordValidation.Body.Contains("release-record --bundle", StringComparison.Ordinal) &&
               libraryRecordValidation.Body.Contains("--manifest", StringComparison.Ordinal) &&
               libraryRecordValidation.Body.Contains("--state prepared", StringComparison.Ordinal) &&
               libraryRecordValidation.Body.Contains("--merged-sha-output", StringComparison.Ordinal) &&
               libraryRecordValidation.Body.Contains("github.token", StringComparison.Ordinal) &&
               !libraryRecordValidation.Body.Contains("--release-facts-output", StringComparison.Ordinal) &&
               libraryRecordValidation.Body.Contains("HEAD^{commit}", StringComparison.Ordinal) &&
               !libraryRecordValidation.Body.Contains("base64 --decode", StringComparison.Ordinal) &&
               !libraryRecordValidation.Body.Contains(".merged_sha", StringComparison.Ordinal),
            "The library workflow must validate prepared via the merged SHA output only.");
        Assert(libraryLiveGuard.Body.Contains("--check-library-live-guard", StringComparison.Ordinal) &&
               libraryLiveGuard.Body.Contains("--merged-sha-file", StringComparison.Ordinal),
            "The library workflow must run the fail-closed live guard from the validated merged SHA before push.");
        Assert(libraryEquality.Body.Contains("--check-library-post-push-equality", StringComparison.Ordinal),
            "The library workflow must prove public packages match the local pack before the GitHub Release.");
        Assert(libraryTrigger.Ordinal < libraryRecord.Ordinal &&
               libraryRecord.Ordinal < libraryRecordValidation.Ordinal &&
               libraryRecordValidation.Ordinal < libraryLiveGuard.Ordinal &&
               libraryLiveGuard.Ordinal < libraryPush.Ordinal,
            "The library record and live guards must precede package publication.");
        Assert(dcbPackage.Contains("body_path: out/library-release-body.md", StringComparison.Ordinal) &&
               dcbPackage.Contains("draft: false", StringComparison.Ordinal),
            "The library release must use the reviewed bilingual body and be explicitly non-draft.");
        var libraryPack = RequireNamedStep(dcbPackageSteps, "Pack NuGet packages");
        var libraryArtifacts = RequireNamedStep(dcbPackageSteps, "Inspect exact package set and dependency groups before push");
        var libraryConsumer = RequireNamedStep(dcbPackageSteps, "Validate Azure Queue V2 packaged consumer and dependency groups");
        Assert(libraryRecordValidation.Ordinal < libraryPack.Ordinal && libraryPack.Ordinal < libraryArtifacts.Ordinal &&
               libraryArtifacts.Ordinal < libraryConsumer.Ordinal && libraryConsumer.Ordinal < libraryLiveGuard.Ordinal,
            "Library pack, local artifact validation and live guard must precede push in that order.");
        Assert(libraryPush.Ordinal < libraryVisibility.Ordinal &&
               libraryVisibility.Ordinal < libraryEquality.Ordinal &&
               libraryEquality.Ordinal < libraryRelease.Ordinal,
            "The library workflow must wait, prove semantic equality, then create its release.");

        Assert(!publish.Contains("base64 --decode", StringComparison.Ordinal),
            "The template workflow must not decode pointer or payload bytes.");
        var publishSteps = ReadNamedWorkflowSteps(publish);
        Assert(publish.Contains("environment: dcb-release", StringComparison.Ordinal),
            "The template workflow job must declare environment: dcb-release.");
        var templateTrigger = RequireNamedStep(publishSteps, "Export triggering template tag object id");
        var templateRecord = RequireNamedStep(publishSteps, "Read immutable host-owned release record");
        var templateRecordValidation = RequireNamedStep(publishSteps, "Validate canonical prepared state before template pack");
        var templateFetch = RequireNamedStep(publishSteps, "Fetch tags before live checks");
        var publishParity = RequireNamedStep(publishSteps, "Verify published library/template parity before pack");
        var packageAvailability = RequireNamedStep(publishSteps, "Wait for all published DCB packages");
        var pack = RequireNamedStep(publishSteps, "Pack Template");
        var packagedConsumer = RequireStepWithRun(
            publishSteps,
            "dcb/tests/Sekiban.Dcb.TemplateValidation/run-packaged-consumer.sh",
            "The publish workflow must run the packaged-consumer/docs path.");
        var push = RequireNamedStep(publishSteps, "Push Template");
        var retryGuard = RequireNamedStep(publishSteps, "Reject changed same-version template before duplicate-safe retry");
        var templateLiveGuard = RequireNamedStep(publishSteps, "Enforce template live guard before push");
        var templateVisibility = RequireNamedStep(publishSteps, "Wait for exact public template visibility");
        var templateEquality = RequireNamedStep(publishSteps, "Prove public template package matches local pack");
        var templateRelease = RequireNamedStep(publishSteps, "Create GitHub Release");
        var templateLiveTag = RequireNamedStep(publishSteps, "Validate live template tag identity before template pack");
        Assert(templateTrigger.Body.Contains("github.event.after", StringComparison.Ordinal) &&
               templateTrigger.Body.Contains("EVENT_AFTER", StringComparison.Ordinal) &&
               templateTrigger.Body.Contains("TRIGGER_TAG_OBJECT_ID", StringComparison.Ordinal),
            "The template workflow must export github.event.after as TRIGGER_TAG_OBJECT_ID on every attempt.");
        Assert(templateRecord.Body.Contains("read-host-release-record.sh", StringComparison.Ordinal) &&
               templateRecord.Body.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal) &&
               templateRecord.Body.Contains("SEKIBAN_RELEASE_RECORD_REF", StringComparison.Ordinal) &&
               !templateRecord.Body.Contains("github.token", StringComparison.Ordinal) &&
               templateRecord.Body.Contains("--state prepared", StringComparison.Ordinal),
            "The template workflow must read the immutable host record at prepared.");
        Assert(templateRecord.Body.Contains("--output-dir", StringComparison.Ordinal) &&
               templateRecord.Body.Contains("--manifest", StringComparison.Ordinal),
            "The template workflow must consume the single-record bundle/manifest reader boundary.");
        Assert(templateRecordValidation.Body.Contains("release-record --bundle", StringComparison.Ordinal) &&
               templateRecordValidation.Body.Contains("--manifest", StringComparison.Ordinal) &&
               templateRecordValidation.Body.Contains("--state prepared", StringComparison.Ordinal) &&
               templateRecordValidation.Body.Contains("--merged-sha-output", StringComparison.Ordinal) &&
               templateRecordValidation.Body.Contains("github.token", StringComparison.Ordinal) &&
               !templateRecordValidation.Body.Contains("--release-facts-output", StringComparison.Ordinal) &&
               !templateRecordValidation.Body.Contains("base64 --decode", StringComparison.Ordinal),
            "The template workflow must validate prepared via the merged SHA output only.");
        Assert(templateFetch.Body.Contains("git fetch --force --tags", StringComparison.Ordinal),
            "The template workflow must fetch tags before live checks.");
        Assert(templateRecord.Ordinal < templateRecordValidation.Ordinal &&
               templateRecordValidation.Ordinal < templateFetch.Ordinal &&
               templateFetch.Ordinal < templateLiveTag.Ordinal &&
               templateLiveTag.Ordinal < pack.Ordinal,
            "The template record gate and fetch-then-live-check ordering must precede template packing.");
        Assert(templateLiveTag.Body.Contains("validate-release-tags.sh", StringComparison.Ordinal) &&
               templateLiveTag.Body.Contains("--check-live-tag", StringComparison.Ordinal) &&
               templateLiveTag.Body.Contains("dcbTemplates-v${VERSION}", StringComparison.Ordinal) &&
               templateLiveTag.Body.Contains("validated-merged-sha.txt", StringComparison.Ordinal) &&
               templateLiveTag.Body.Contains("$MERGED_SHA", StringComparison.Ordinal) &&
               !templateLiveTag.Body.Contains("base64 --decode", StringComparison.Ordinal) &&
               !templateLiveTag.Body.Contains("jq -r '.content'", StringComparison.Ordinal),
            "The template workflow must compare the live template tag using the validated merged SHA file.");
        Assert(publishParity.Body.Contains("validate-release-tags.sh --check-publish-parity", StringComparison.Ordinal),
            "The publish parity workflow step must run the parity gate.");
        Assert(publishParity.Body.Contains("--check-library-verified", StringComparison.Ordinal),
            "The template workflow must require live library release verification before packing.");
        Assert(!publishParity.Body.Contains("git rev-list -n 1 \"dcb-v${VERSION}\"", StringComparison.Ordinal) &&
               publishParity.Body.Contains("git rev-list -n 1 \"$GITHUB_REF_NAME\"", StringComparison.Ordinal) &&
               publishParity.Body.Contains("--check-library-verified", StringComparison.Ordinal),
            "The template workflow must delegate live library identity and ancestry to the evidence gate.");
        Assert(packageAvailability.Body.Contains("validate-release-tags.sh --wait-for-published-packages", StringComparison.Ordinal),
            "The package-availability workflow step must run the availability gate.");
        Assert(publishParity.Ordinal < pack.Ordinal && packageAvailability.Ordinal < pack.Ordinal,
            "Publish parity and package-availability gates must run before Pack Template.");
        Assert(pack.Ordinal < packagedConsumer.Ordinal && packagedConsumer.Ordinal < push.Ordinal,
            "The publish workflow must run the packaged-consumer/docs path before Push Template.");
        Assert(publish.Contains("validate-release-tags.sh \\\n            --check-package-manifest", StringComparison.Ordinal),
            "The template publish workflow must retain the exact library manifest gate.");
        Assert(publish.Contains("docs/releases/dcbTemplates-v${VERSION}.en.md", StringComparison.Ordinal) &&
               publish.Contains("docs/releases/dcbTemplates-v${VERSION}.ja.md", StringComparison.Ordinal),
            "The template publish workflow must require both reviewed template release bodies.");
        Assert(publish.Contains("release-bodies --repo-root", StringComparison.Ordinal) &&
               publish.Contains("--kind template", StringComparison.Ordinal),
            "The template publish workflow must invoke the bilingual template body validator before push.");
        Assert(publish.Contains("body_path: out/template-release-body.md", StringComparison.Ordinal) &&
               publish.Contains("draft: false", StringComparison.Ordinal),
            "The template release must use the reviewed bilingual body and be explicitly non-draft.");
        Assert(push.Body.Contains("--skip-duplicate", StringComparison.Ordinal),
            "The template package push must allow an unchanged-tag transient retry.");
        Assert(retryGuard.Body.Contains("--check-template-retry", StringComparison.Ordinal) &&
               retryGuard.Body.Contains("--request-timeout-seconds", StringComparison.Ordinal),
            "The template workflow must reject changed same-version content before its duplicate-safe retry.");
        Assert(templateLiveGuard.Body.Contains("--check-template-live-guard", StringComparison.Ordinal) &&
               templateLiveGuard.Body.Contains("--merged-sha-file", StringComparison.Ordinal),
            "The template workflow must run the fail-closed live guard before push.");
        Assert(templateEquality.Body.Contains("--check-template-post-push-equality", StringComparison.Ordinal),
            "The template workflow must prove the public template package matches the local pack before the GitHub Release.");
        Assert(packagedConsumer.Ordinal < retryGuard.Ordinal && retryGuard.Ordinal < templateLiveGuard.Ordinal &&
               templateLiveGuard.Ordinal < push.Ordinal,
            "The immutable same-version and live guards must run before the duplicate-safe package push.");
        Assert(push.Ordinal < templateVisibility.Ordinal &&
               templateVisibility.Ordinal < templateEquality.Ordinal &&
               templateEquality.Ordinal < templateRelease.Ordinal,
            "The template workflow must wait, prove semantic equality, then create its release.");
    }

    private static void ValidateStageCheckWorkflow(string repoRoot)
    {
        var path = Path.Combine(repoRoot, ".github", "workflows", "dcb_release_record_check.yml");
        Assert(File.Exists(path), "The hardened stage-check workflow is missing.");
        var text = File.ReadAllText(path);
        Assert(text.Contains("workflow_dispatch:", StringComparison.Ordinal),
            "The stage-check workflow must be workflow_dispatch only.");
        Assert(!Regex.IsMatch(text, @"^\s*push:", RegexOptions.Multiline, RegexTimeout) &&
               !Regex.IsMatch(text, @"^\s*pull_request:", RegexOptions.Multiline, RegexTimeout) &&
               !text.Contains("pull_request_target", StringComparison.Ordinal),
            "The stage-check workflow must not add push/pull_request triggers.");
        Assert(text.Contains("contents: read", StringComparison.Ordinal) &&
               !text.Contains("contents: write", StringComparison.Ordinal),
            "The stage-check workflow permissions must be contents: read only.");
        Assert(text.Contains("environment: dcb-release", StringComparison.Ordinal),
            "The stage-check job must declare environment: dcb-release.");
        Assert(text.Contains("type: choice", StringComparison.Ordinal) &&
               text.Contains("- prepared", StringComparison.Ordinal) &&
               text.Contains("- complete", StringComparison.Ordinal) &&
               !text.Contains("libraries-verified", StringComparison.Ordinal),
            "The stage-check state input must be a fixed choice over the prepared and complete.");
        Assert(text.Contains("- library", StringComparison.Ordinal) && text.Contains("- template", StringComparison.Ordinal) &&
               text.Contains("INPUT_KIND: ${{ inputs.kind }}", StringComparison.Ordinal) &&
               text.Contains("--kind \"$INPUT_KIND\"", StringComparison.Ordinal) &&
               text.Contains("ref: ${{ github.sha }}", StringComparison.Ordinal) &&
               text.Contains("ref: ${{ inputs.candidate }}\n          path: candidate\n          fetch-depth: 0", StringComparison.Ordinal) &&
               text.Contains("--repo-root \"$GITHUB_WORKSPACE/candidate\"", StringComparison.Ordinal) &&
               text.Contains("git -C \"$GITHUB_WORKSPACE/candidate\"", StringComparison.Ordinal),
            "Stage check must build dispatched tooling and inspect a separate full candidate checkout by kind.");
        Assert(text.Contains("refs/heads/main", StringComparison.Ordinal),
            "The stage-check workflow must refuse unless github.ref is refs/heads/main.");
        Assert(!WorkflowRunBlocksContainInputInterpolation(text),
            "Stage-check inputs must not appear as ${{ inputs.* }} inside run: blocks.");
        Assert(text.Contains("INPUT_VERSION: ${{ inputs.version }}", StringComparison.Ordinal) &&
               text.Contains("INPUT_STATE: ${{ inputs.state }}", StringComparison.Ordinal) &&
               text.Contains("INPUT_REF: ${{ inputs.ref }}", StringComparison.Ordinal) &&
               text.Contains("INPUT_CANDIDATE: ${{ inputs.candidate }}", StringComparison.Ordinal),
            "Stage-check inputs must reach scripts only through env:.");
        Assert(text.Contains(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-preview(0[1-9]|[1-9][0-9]))?$", StringComparison.Ordinal) &&
               text.Contains("^[0-9a-fA-F]{40}$", StringComparison.Ordinal),
            "Stage-check must validate version and 40-hex ref/candidate patterns.");
        Assert(text.Contains("read-host-release-record.sh", StringComparison.Ordinal) &&
               text.Contains("release-record --bundle", StringComparison.Ordinal) &&
               text.Contains("--merged-sha-output", StringComparison.Ordinal) &&
               text.Contains("actions: read", StringComparison.Ordinal) &&
               text.Contains("GH_TOKEN: ${{ github.token }}", StringComparison.Ordinal) &&
               text.Contains("RECORD_REF: ${{ vars.SEKIBAN_RELEASE_RECORD_REF }}", StringComparison.Ordinal) &&
               text.Contains("test \"$INPUT_REF\" = \"$RECORD_REF\"", StringComparison.Ordinal) &&
               text.Contains("fetch-depth: 0", StringComparison.Ordinal) &&
               !text.Contains("--release-facts-output", StringComparison.Ordinal),
            "Stage-check must call read-host-release-record.sh and release-record with the merged SHA output.");
        Assert(text.Contains("INPUT_CANDIDATE", StringComparison.Ordinal) &&
               text.Contains("HEAD^{commit}", StringComparison.Ordinal),
            "Stage-check must compare validated merged SHA to candidate and HEAD.");
        Assert(!text.Contains("set -x", StringComparison.Ordinal) &&
               !text.Contains("actions/upload-artifact", StringComparison.Ordinal),
            "Stage-check must not use set -x or artifact uploads.");
    }

    private static void ValidateTokenEnvironments(string repoRoot)
    {
        var workflowRoot = Path.Combine(repoRoot, ".github", "workflows");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["packagesDcb.yml"] = "build",
            ["packagesDcbTemplate.yml"] = "build",
            ["dcb_release_record_check.yml"] = "check"
        };
        var observed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(workflowRoot, "*.yml"))
        {
            var name = Path.GetFileName(path);
            var text = File.ReadAllText(path);
            if (!text.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal))
            {
                continue;
            }

            Assert(expected.ContainsKey(name),
                $"Unexpected workflow reads SEKIBAN_RELEASE_RECORD_TOKEN without dcb-release ownership: {name}");
            var jobs = ReadWorkflowJobs(text);
            var tokenJobs = jobs.Where(job => job.Body.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal)).ToArray();
            Assert(tokenJobs.Length == 1 && tokenJobs[0].Name == expected[name],
                $"Token-reading workflow {name} must use only its expected token-reading job.");
            Assert(Regex.IsMatch(tokenJobs[0].Body, @"^    environment: dcb-release\s*$", RegexOptions.Multiline, RegexTimeout),
                $"Token-reading job in {name} must declare environment: dcb-release.");
            observed[name] = expected[name];
        }

        Assert(observed.Count == expected.Count,
            "Exactly packagesDcb.yml, packagesDcbTemplate.yml, and dcb_release_record_check.yml may read the release-record token.");

        var validationWorkflow = Path.Combine(workflowRoot, "dcb_template_validation.yml");
        var validationText = File.ReadAllText(validationWorkflow);
        Assert(!validationText.Contains("SEKIBAN_RELEASE_RECORD_TOKEN", StringComparison.Ordinal) &&
               !validationText.Contains("environment: dcb-release", StringComparison.Ordinal),
            "dcb_template_validation.yml must neither read the release-record token nor declare dcb-release.");
    }

    private static bool WorkflowRunBlocksContainInputInterpolation(string workflow)
    {
        var lines = workflow.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var insideRunBlock = false;
        var runBlockIndent = string.Empty;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (Regex.IsMatch(line, @"^\s*run:\s*(?:\||[^\n]*$)", RegexOptions.CultureInvariant, RegexTimeout))
            {
                if (line.Contains("${{ inputs.", StringComparison.Ordinal))
                {
                    return true;
                }

                if (line.TrimEnd().EndsWith("|", StringComparison.Ordinal))
                {
                    insideRunBlock = true;
                    runBlockIndent = Regex.Match(line, @"^(\s*)", RegexOptions.CultureInvariant, RegexTimeout).Groups[1].Value + "  ";
                }
                else
                {
                    insideRunBlock = false;
                }

                continue;
            }

            if (!insideRunBlock)
            {
                continue;
            }

            if (line.Length == 0 || line.StartsWith(runBlockIndent, StringComparison.Ordinal))
            {
                if (line.Contains("${{ inputs.", StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            insideRunBlock = false;
        }

        return false;
    }

    private static void ValidateConsumerScripts(
        string repoRoot,
        string packagedConsumerScript,
        string azureQueueConsumerScript)
    {
        var script = File.ReadAllText(packagedConsumerScript);
        var azureQueueScript = File.ReadAllText(azureQueueConsumerScript);
        Assert(script.Contains("packageSourceMapping", StringComparison.Ordinal) &&
               script.Contains("package pattern=\"Sekiban.Dcb.*\"", StringComparison.Ordinal) &&
               script.Contains("missing-local-feed", StringComparison.Ordinal),
            "The template packaged-consumer must isolate DCB packages to the supplied local feed and reject omissions.");
        Assert(File.ReadAllText(Path.Combine(repoRoot, "dcb", "tests", "Sekiban.Dcb.TemplateValidation", "run-status-composition.sh"))
                   .Contains("packageSourceMapping", StringComparison.Ordinal),
            "The status-composition consumer must use the same local-feed source mapping.");
        Assert(azureQueueScript.Contains(
                "dotnet run --project \"$project/consumer.csproj\"",
                StringComparison.Ordinal),
            "The Azure Queue packaged-consumer path must execute each built consumer, not only compile it.");
        Assert(azureQueueScript.Contains("packageSourceMapping", StringComparison.Ordinal) &&
               azureQueueScript.Contains("package pattern=\"Sekiban.Dcb.*\"", StringComparison.Ordinal) &&
               azureQueueScript.Contains("missing exact DCB artifact", StringComparison.Ordinal),
            "The Azure Queue packaged-consumer must isolate DCB packages to its supplied local feed.");
        Assert(azureQueueScript.Contains("SEKIBAN_G76_FORCE_CONSUMER_THROW", StringComparison.Ordinal) &&
               azureQueueScript.Contains("deterministic packaged-consumer failure probe", StringComparison.Ordinal),
            "The Azure Queue packaged-consumer must expose an unconditional failure probe.");
        var sourceStage = script.IndexOf("\"$validator\" source", StringComparison.Ordinal);
        var docsCurrencyStage = script.IndexOf("\"$validator\" docs-currency", StringComparison.Ordinal);
        var packageBoundary = script.IndexOf("if [[ -z \"$package_path\" ]]; then", StringComparison.Ordinal);
        Assert(sourceStage >= 0 && docsCurrencyStage >= 0 && packageBoundary >= 0 &&
               sourceStage < docsCurrencyStage && docsCurrencyStage < packageBoundary,
            "The packaged-consumer source phase must run the docs-currency stage after source validation and before packing.");
        Assert(script.Contains(
                "bash \"$version_derivation_check\" --postgres-harness \"$postgres_harness\" --repo-root \"$repo_root\"",
                StringComparison.Ordinal),
            "The packaged-consumer path must run the PostgreSQL SHA-derived version check against the real harness.");
    }

    private static bool IsEffectivelyPackable(string projectPath)
    {
        var document = XDocument.Load(projectPath);
        var values = document
            .Descendants()
            .Where(element => element.Name.LocalName == "IsPackable")
            .Select(element => element.Value.Trim())
            .ToArray();
        return values.All(value => !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase));
    }

    private static string ToRepoPath(string repoRoot, string path) =>
        Path.GetRelativePath(repoRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    // These repository workflows use block YAML with two-space job headers.
    private static IReadOnlyList<(string Name, string Body)> ReadWorkflowJobs(string workflow)
    {
        var text = workflow.Replace("\r\n", "\n", StringComparison.Ordinal);
        var jobs = text[(text.IndexOf("jobs:\n", StringComparison.Ordinal) + "jobs:\n".Length)..];
        var headers = Regex.Matches(jobs, @"^  (?<name>[\w-]+):\s*$", RegexOptions.Multiline, RegexTimeout);
        return headers.Cast<Match>().Select((match, index) =>
            (match.Groups["name"].Value, jobs[match.Index..(index + 1 < headers.Count ? headers[index + 1].Index : jobs.Length)])).ToArray();
    }

    private static string RequireWorkflowJob(string workflow, string name)
    {
        var jobs = ReadWorkflowJobs(workflow).Where(job => job.Name == name).ToArray();
        Assert(jobs.Length == 1, $"Expected exactly one workflow job named '{name}'.");
        return jobs[0].Body;
    }

    private static void ValidateTrustedPublishing(string workflow, string pushName, string guardName)
    {
        const string loginAction = "NuGet/login@8d196754b4036150537f80ac539e15c2f1028841";
        Assert(workflow.Contains("  workflow_dispatch:", StringComparison.Ordinal),
            "Trusted Publishing requires workflow_dispatch.");
        Assert(!workflow.Contains("secrets.NUGET_APIKEY", StringComparison.Ordinal),
            "Trusted Publishing must not use secrets.NUGET_APIKEY.");
        var build = RequireWorkflowJob(workflow, "build");
        var check = RequireWorkflowJob(workflow, "trusted-publishing-check");
        bool JobLine(string job, string line) => Regex.IsMatch(job, "^    " + Regex.Escape(line) + @"\s*$", RegexOptions.Multiline, RegexTimeout);
        Assert(JobLine(build, "environment: dcb-release"), "Trusted Publishing build must declare environment: dcb-release.");
        Assert(JobLine(build, "if: github.event_name == 'push'"), "Trusted Publishing build must run only on push.");
        string[] Permissions(string job)
        {
            var block = Regex.Match(job, @"^    permissions:\s*\n(?<entries>(?:^      [^\n]*\n)+)", RegexOptions.Multiline, RegexTimeout);
            return block.Groups["entries"].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Order(StringComparer.Ordinal).ToArray();
        }
        Assert(Permissions(build).SequenceEqual(new[] { "actions: read", "contents: write", "id-token: write" }),
            "Trusted Publishing build requires actions: read, contents: write, id-token: write.");
        var steps = ReadNamedWorkflowSteps(build);
        var login = RequireNamedStep(steps, "Mint short-lived NuGet key");
        var push = RequireNamedStep(steps, pushName);
        var guard = RequireNamedStep(steps, guardName);
        bool PinnedLogin(WorkflowStep step) => step.Body.Contains("        uses: " + loginAction + "\n", StringComparison.Ordinal) &&
            step.Body.Contains("          user: ${{ secrets.NUGET_USER }}", StringComparison.Ordinal);
        Assert(PinnedLogin(login) && login.Body.Contains("        id: nuget-login", StringComparison.Ordinal),
            "Trusted Publishing build requires the pinned nuget-login with NUGET_USER.");
        // Count every step, including unnamed uses/run steps, for adjacency.
        var allSteps = Regex.Matches(build, @"^      - ", RegexOptions.Multiline, RegexTimeout).Cast<Match>().Select(match => match.Index).ToArray();
        var loginIndex = build.IndexOf(login.Body, StringComparison.Ordinal);
        var pushIndex = build.IndexOf(push.Body, StringComparison.Ordinal);
        Assert(guard.Ordinal < login.Ordinal && Array.IndexOf(allSteps, pushIndex) == Array.IndexOf(allSteps, loginIndex) + 1,
            "Trusted Publishing login must follow the live guard and be directly before push.");
        Assert(push.Body.Contains("        env:\n          NUGET_APIKEY: ${{ steps.nuget-login.outputs.NUGET_API_KEY }}", StringComparison.Ordinal) &&
               push.Body.Contains("--api-key \"$NUGET_APIKEY\"", StringComparison.Ordinal) &&
               push.Body.Contains("--skip-duplicate", StringComparison.Ordinal),
            "Trusted Publishing push must use the login output through env and --skip-duplicate.");
        Assert(JobLine(check, "environment: dcb-release") && JobLine(check, "if: github.event_name == 'workflow_dispatch'") &&
               Permissions(check).SequenceEqual(new[] { "id-token: write" }),
            "Trusted Publishing check requires its dispatch condition, environment and only id-token: write.");
        var checkSteps = ReadNamedWorkflowSteps(check);
        Assert(Regex.Matches(check, @"^      - ", RegexOptions.Multiline, RegexTimeout).Count == 1 &&
               checkSteps.Count == 1 && checkSteps[0].Name == "Verify Trusted Publishing login" && PinnedLogin(checkSteps[0]) &&
               !Regex.IsMatch(check, @"^\s*(?:- )?run:", RegexOptions.Multiline, RegexTimeout) &&
               !check.Contains("actions/checkout", StringComparison.Ordinal) && !check.Contains("dotnet nuget push", StringComparison.Ordinal),
            "Trusted Publishing check must contain exactly one pinned login step, no checkout, run or push.");
    }

    private static IReadOnlyList<WorkflowStep> ReadNamedWorkflowSteps(string workflow)
    {
        var lines = workflow.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var starts = new List<(int Index, string Indent, string Name)>();
        for (var index = 0; index < lines.Length; index++)
        {
            var match = Regex.Match(
                lines[index],
                @"^(?<indent>[ \t]*)-\s+name:\s*(?<name>.+?)\s*$",
                RegexOptions.CultureInvariant,
                RegexTimeout);
            if (match.Success)
            {
                starts.Add((index, match.Groups["indent"].Value, match.Groups["name"].Value));
            }
        }

        var result = new List<WorkflowStep>(starts.Count);
        for (var index = 0; index < starts.Count; index++)
        {
            var current = starts[index];
            var nextStep = lines.Length;
            for (var candidate = current.Index + 1; candidate < lines.Length; candidate++)
            {
                if (lines[candidate].StartsWith($"{current.Indent}- ", StringComparison.Ordinal))
                {
                    nextStep = candidate;
                    break;
                }
            }

            result.Add(new WorkflowStep(
                current.Name,
                string.Join("\n", lines[current.Index..nextStep]),
                index));
        }

        return result;
    }

    private static WorkflowStep RequireNamedStep(IReadOnlyList<WorkflowStep> steps, string name)
    {
        var matches = steps.Where(step => string.Equals(step.Name, name, StringComparison.Ordinal)).ToArray();
        Assert(matches.Length == 1, $"Expected exactly one workflow step named '{name}', found {matches.Length}.");
        return matches[0];
    }

    private static WorkflowStep RequireStepWithRun(IReadOnlyList<WorkflowStep> steps, string command, string message)
    {
        var matches = steps.Where(step => step.Body.Contains(command, StringComparison.Ordinal)).ToArray();
        Assert(matches.Length == 1, $"{message} Found {matches.Length} matching workflow steps.");
        return matches[0];
    }

    private static void CreatePackageMutation(string source, string destination, string kind, string expectedVersion)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        Assert(File.Exists(source), $"Package mutation source does not exist: {source}");
        Assert(!File.Exists(destination), $"Package mutation destination already exists: {destination}");
        File.Copy(source, destination);

        using var archive = ZipFile.Open(destination, ZipArchiveMode.Update);
        var readmeEntries = archive.Entries
            .Where(entry => string.Equals(entry.FullName.Replace('\\', '/'), "README.md", StringComparison.Ordinal))
            .ToArray();
        Assert(readmeEntries.Length == 1, "Package mutation requires exactly one root README.md.");
        var readme = ReadArchiveEntry(readmeEntries[0]);
        var requiredPayload = $"Sekiban.Dcb {expectedVersion}";
        var replacement = kind switch
        {
            "readme-version-mismatch" => $"Sekiban.Dcb 0.0.0",
            _ => throw new InvalidOperationException($"Unknown package mutation kind '{kind}'.")
        };
        Assert(readme.Contains(requiredPayload, StringComparison.Ordinal),
            $"Package mutation source README does not contain '{requiredPayload}'.");

        readmeEntries[0].Delete();
        var replacementEntry = archive.CreateEntry("README.md", CompressionLevel.Optimal);
        using var stream = replacementEntry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(readme.Replace(requiredPayload, replacement, StringComparison.Ordinal));
    }

    private static void CreateMutation(string source, string destination, string kind, string? staleVersion)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        Assert(Directory.Exists(source), $"Mutation source does not exist: {source}");
        Assert(!Directory.Exists(destination), $"Mutation destination already exists: {destination}");
        CopyDirectory(source, destination);

        var csproj = Directory.EnumerateFiles(destination, "*.csproj", SearchOption.AllDirectories)
            .First(HasDcbPackageReference);
        switch (kind)
        {
            case "broken-reference":
                var brokenProps = Directory.EnumerateFiles(destination, PropsFileName, SearchOption.AllDirectories).Single();
                var brokenPropsDocument = XDocument.Load(brokenProps, LoadOptions.PreserveWhitespace);
                brokenPropsDocument.Descendants().Single(element => element.Name.LocalName == VersionProperty).Value = NonexistentPackageVersion;
                brokenPropsDocument.Save(brokenProps);
                return;

            case "currency":
                var props = Directory.EnumerateFiles(destination, PropsFileName, SearchOption.AllDirectories).Single();
                var propsDocument = XDocument.Load(props, LoadOptions.PreserveWhitespace);
                propsDocument.Descendants().Single(element => element.Name.LocalName == VersionProperty).Value = staleVersion!;
                propsDocument.Save(props);
                return;

            case "missing-props":
                File.Delete(Directory.EnumerateFiles(destination, PropsFileName, SearchOption.AllDirectories).Single());
                return;

            case "missing-import":
                var importDocument = XDocument.Load(csproj, LoadOptions.PreserveWhitespace);
                importDocument.Descendants().First(element =>
                    element.Name.LocalName == "Import" &&
                    element.Attribute("Project")?.Value.EndsWith(PropsFileName, StringComparison.Ordinal) == true).Remove();
                importDocument.Save(csproj);
                return;

            case "missing-mv-registration":
                var program = Directory.EnumerateFiles(destination, "Program.cs", SearchOption.AllDirectories)
                    .Single(path => path.Contains("ApiService", StringComparison.Ordinal));
                var programSource = File.ReadAllText(program);
                const string registration = "builder.Services.AddSekibanDcbMaterializedViewOrleans();";
                Assert(programSource.Contains(registration, StringComparison.Ordinal), "Expected Orleans MV registration was not found.");
                File.WriteAllText(program, programSource.Replace(registration, string.Empty, StringComparison.Ordinal));
                return;

            default:
                throw new InvalidOperationException($"Unknown mutation kind '{kind}'.");
        }
    }

    private static bool HasDcbPackageReference(string csprojPath)
    {
        var document = XDocument.Load(csprojPath);
        return DcbReferences(document).Any();
    }

    private static IEnumerable<XElement> DcbReferences(XDocument document) =>
        document.Descendants().Where(element =>
            element.Name.LocalName == "PackageReference" &&
            element.Attribute("Include")?.Value.StartsWith("Sekiban.Dcb.", StringComparison.Ordinal) == true);

    private static string GetAuthorityRoot(string contentRoot, string csprojPath, bool requireAllTemplateRoots)
    {
        if (!requireAllTemplateRoots)
        {
            return contentRoot;
        }

        var relative = Path.GetRelativePath(contentRoot, csprojPath);
        var templateRoot = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        var authorityRoot = Path.Combine(contentRoot, templateRoot);
        Assert(Templates.Any(template => template.Root == templateRoot),
            $"{csprojPath} is not below one of the five DCB template roots.");
        return authorityRoot;
    }

    private static void AssertImportsNearestAuthority(XDocument document, string csprojPath, string authorityRoot)
    {
        var expectedProps = Path.GetFullPath(Path.Combine(authorityRoot, PropsFileName));
        var importPaths = document.Descendants()
            .Where(element => element.Name.LocalName == "Import")
            .Select(element => element.Attribute("Project")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => ValidationProcessSupport.ResolveImportPath(csprojPath, value!))
            .ToArray();
        Assert(importPaths.Any(path => string.Equals(path, expectedProps, StringComparison.Ordinal)),
            $"{csprojPath} must explicitly import its nearest {PropsFileName} authority.");
    }

    private static string? ReadPropertyValue(string propsPath, string propertyName) =>
        XDocument.Load(propsPath).Descendants().SingleOrDefault(element => element.Name.LocalName == propertyName)?.Value.Trim();

    private static bool EvaluateProperty(string csprojPath, string property, string expected)
    {
        var result = ValidationProcessSupport.RunProcess("dotnet", "msbuild", csprojPath, "-nologo", $"-getProperty:{property}");
        return result.ExitCode == 0 &&
               (result.Output.Trim() == expected ||
                Regex.IsMatch(result.Output, $@"\b{Regex.Escape(property)}\b[^\r\n]*{Regex.Escape(expected)}", RegexOptions.CultureInvariant, RegexTimeout) ||
                result.Output.Contains($"\"{property}\": \"{expected}\"", StringComparison.Ordinal));
    }

    private static int FindMatchingBrace(string source, int openingBrace)
    {
        Assert(openingBrace >= 0, "Expected opening brace was not found.");
        var depth = 0;
        for (var index = openingBrace; index < source.Length; index++)
        {
            switch (source[index])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return index;
                    }

                    break;
            }
        }

        throw new InvalidOperationException("Expected matching closing brace was not found.");
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record TemplateSpec(string Root, string ShortName, string Solution);

    private sealed record DcbVersionMatch(string Source, string Version);

    private sealed record WorkflowStep(string Name, string Body, int Ordinal);

}
