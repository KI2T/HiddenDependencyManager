using System.Text.RegularExpressions;
using System.Xml.Linq;
using HiddenDependencyManager.Models;

namespace HiddenDependencyManager.Services;

/// <summary>
/// Builds a best-effort transitive dependency graph from Maven POM metadata.
/// It deliberately does not execute Maven, Gradle, Java, or project build logic.
/// </summary>
internal sealed class HiddenDependencyResolver
{
    private const int MaximumTraversalPaths = 500;
    private const int MaximumDepth = 16;

    private readonly MavenCentralClient _maven;
    private readonly Action<string, string>? _log;
    private readonly Dictionary<string, PomModel> _modelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingModels = new(StringComparer.OrdinalIgnoreCase);

    public HiddenDependencyResolver(MavenCentralClient maven, Action<string, string>? log = null)
    {
        _maven = maven;
        _log = log;
    }

    public async Task<IReadOnlyList<DependencyItem>> ResolveAsync(
        IReadOnlyList<DependencyItem> explicitDependencies,
        IReadOnlyDictionary<string, string> currentManagedVersions,
        IReadOnlyDictionary<string, string> selectedBomVersions,
        CancellationToken cancellationToken,
        bool useMavenConflictResolution = false)
    {
        _modelCache.Clear();
        _loadingModels.Clear();

        var explicitKeys = new HashSet<string>(
            explicitDependencies.Select(item => GetGa(item.Group, item.Artifact)),
            StringComparer.OrdinalIgnoreCase);

        var discovered = new Dictionary<string, ResolvedNode>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<TraversalNode>();
        var visitedPaths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var rootVersions = new Dictionary<string, (string Group, string Artifact, string Version)>(StringComparer.OrdinalIgnoreCase);
        foreach (DependencyItem dependency in explicitDependencies)
        {
            string ga = GetGa(dependency.Group, dependency.Artifact);
            string version = GetCurrentVersion(dependency, currentManagedVersions, useMavenConflictResolution);
            if (!IsUsableVersion(version))
            {
                _log?.Invoke("WARN", $"Cannot inspect transitives of {ga}: no fixed current version could be resolved.");
                continue;
            }

            if (!rootVersions.TryGetValue(ga, out var existingRoot))
            {
                rootVersions[ga] = (dependency.Group, dependency.Artifact, version);
            }
            else if (!useMavenConflictResolution && MavenVersionComparer.Compare(version, existingRoot.Version) > 0)
            {
                _log?.Invoke("INFO", $"Multiple explicit declarations for {ga}: traversal uses {version} instead of {existingRoot.Version}.");
                rootVersions[ga] = (dependency.Group, dependency.Artifact, version);
            }
            else if (useMavenConflictResolution && !version.Equals(existingRoot.Version, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke("WARN", $"Duplicate direct Maven dependency {ga} declares both {existingRoot.Version} and {version}; the first declaration is used for hidden dependency traversal.");
            }
        }

        foreach (KeyValuePair<string, (string Group, string Artifact, string Version)> root in rootVersions)
        {
            queue.Enqueue(new TraversalNode(
                root.Value.Group,
                root.Value.Artifact,
                root.Value.Version,
                1,
                root.Key,
                new HashSet<string>(explicitDependencies
                    .FirstOrDefault(item => GetGa(item.Group, item.Artifact).Equals(root.Key, StringComparison.OrdinalIgnoreCase))?.MavenExclusions
                    ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase),
                explicitDependencies.Any(item => GetGa(item.Group, item.Artifact).Equals(root.Key, StringComparison.OrdinalIgnoreCase) && item.IsRuntimeDependency)));
        }

        int processed = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TraversalNode node = queue.Dequeue();
            string nodeGa = GetGa(node.Group, node.Artifact);
            if (!explicitKeys.Contains(nodeGa) && discovered.TryGetValue(nodeGa, out ResolvedNode? selectedNode))
            {
                if (useMavenConflictResolution)
                {
                    // Maven uses the nearest definition; at the same depth, the first encountered wins.
                    if (node.Depth > selectedNode.Depth ||
                        (node.Depth == selectedNode.Depth && !selectedNode.Version.Equals(node.Version, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                else if (!selectedNode.Version.Equals(node.Version, StringComparison.OrdinalIgnoreCase) &&
                         MavenVersionComparer.Compare(node.Version, selectedNode.Version) < 0)
                {
                    continue;
                }
            }

            string coordinate = GetCoordinate(node.Group, node.Artifact, node.Version);
            if (node.Depth > MaximumDepth)
            {
                _log?.Invoke("WARN", $"Maximum transitive depth ({MaximumDepth}) reached at {coordinate}; deeper dependencies were skipped.");
                continue;
            }

            string exclusionsKey = string.Join(",", node.Exclusions.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
            // Runtime and test-only paths must be traversed independently so the
            // runtime flag also reaches dependencies several levels down the graph.
            string traversalKey = coordinate + "|" + exclusionsKey + "|" + (node.IsRuntimeDependency ? "runtime" : "nonruntime");
            if (visitedPaths.TryGetValue(traversalKey, out int previousDepth) && previousDepth <= node.Depth)
                continue;
            visitedPaths[traversalKey] = node.Depth;

            if (++processed > MaximumTraversalPaths)
            {
                _log?.Invoke("WARN", $"Maximum traversal limit ({MaximumTraversalPaths}) reached. Remaining transitive dependencies were skipped.");
                break;
            }

            PomModel model;
            try
            {
                model = await LoadPomModelAsync(node.Group, node.Artifact, node.Version, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", $"Cannot read POM for {coordinate}: {ex.Message}");
                continue;
            }

            foreach (PomDependency rawDependency in model.Dependencies.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string ga = GetGa(rawDependency.Group, rawDependency.Artifact);
                if (IsExcluded(node.Exclusions, rawDependency.Group, rawDependency.Artifact))
                    continue;

                PomDependency dependency = ApplyDependencyManagement(rawDependency, model.ManagedDependencies);
                if (dependency.Optional || IsNonTransitiveScope(dependency.Scope))
                    continue;

                string resolvedVersion = ResolveVersion(dependency, currentManagedVersions, useMavenConflictResolution);
                if (!IsUsableVersion(resolvedVersion))
                {
                    _log?.Invoke("WARN", $"Skipped {ga} declared by {coordinate}: no fixed version was found in dependencyManagement or the dependency POM.");
                    continue;
                }

                if (explicitKeys.Contains(ga))
                {
                    // The direct declaration is already represented in the main table and is
                    // traversed separately from the root queue at its declared/managed version.
                    continue;
                }

                if (!discovered.TryGetValue(ga, out ResolvedNode? existing) || existing is null)
                {
                    existing = new ResolvedNode(dependency.Group, dependency.Artifact, resolvedVersion,
                        node.Path + " -> " + ga, node.Depth + 1, node.IsRuntimeDependency);
                    discovered[ga] = existing;
                }
                else if (node.IsRuntimeDependency && !existing.IsRuntimeDependency)
                {
                    // Prefer a runtime-path version over a version seen only from test roots.
                    existing.IsRuntimeDependency = true;
                    existing.Version = resolvedVersion;
                    existing.Path = node.Path + " -> " + ga;
                    existing.Depth = node.Depth + 1;
                }

                if (useMavenConflictResolution)
                {
                    int candidateDepth = node.Depth + 1;
                    if (candidateDepth < existing.Depth)
                    {
                        string previousVersion = existing.Version;
                        existing.Version = resolvedVersion;
                        existing.Path = node.Path + " -> " + ga;
                        existing.Depth = candidateDepth;
                        if (!resolvedVersion.Equals(previousVersion, StringComparison.OrdinalIgnoreCase))
                            _log?.Invoke("INFO", $"Maven nearest-definition conflict for {ga}: selected nearer version {resolvedVersion} over {previousVersion}.");
                    }
                    else if (candidateDepth == existing.Depth && !resolvedVersion.Equals(existing.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        _log?.Invoke("INFO", $"Maven equal-depth conflict for {ga}: keeping first encountered version {existing.Version} over {resolvedVersion}.");
                    }
                }
                else if (MavenVersionComparer.Compare(resolvedVersion, existing.Version) > 0)
                {
                    // Gradle normally selects the newest version in a version conflict.
                    // This simple Maven-version comparison is an approximation, not Gradle's full resolver.
                    string previousVersion = existing.Version;
                    existing.Version = resolvedVersion;
                    existing.Path = node.Path + " -> " + ga;
                    existing.Depth = node.Depth + 1;
                    _log?.Invoke("INFO", $"Version conflict for {ga}: selected {resolvedVersion} over {previousVersion}.");
                }

                var nextExclusions = new HashSet<string>(node.Exclusions, StringComparer.OrdinalIgnoreCase);
                foreach (string exclusion in dependency.Exclusions)
                    nextExclusions.Add(exclusion);

                if (existing.Version.Equals(resolvedVersion, StringComparison.OrdinalIgnoreCase))
                {
                    queue.Enqueue(new TraversalNode(
                        dependency.Group,
                        dependency.Artifact,
                        resolvedVersion,
                        node.Depth + 1,
                        node.Path + " -> " + ga,
                        nextExclusions,
                        node.IsRuntimeDependency));
                }
            }

            if (processed % 10 == 0)
                _log?.Invoke("INFO", $"Transitive POM scan: {processed} traversal paths inspected, {discovered.Count} hidden artifacts found...");
        }

        var result = new List<DependencyItem>(discovered.Count);
        foreach (ResolvedNode node in discovered.Values.OrderBy(item => item.Group, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.Artifact, StringComparer.OrdinalIgnoreCase))
        {
            string ga = GetGa(node.Group, node.Artifact);
            result.Add(new DependencyItem
            {
                Configuration = "transitive",
                Group = node.Group,
                Artifact = node.Artifact,
                RequestedVersion = "",
                CurrentManagedVersion = node.Version,
                BomVersion = selectedBomVersions.TryGetValue(ga, out string? bomVersion) ? bomVersion : null,
                OriginalLine = "",
                Scope = "Hidden",
                ResolutionPath = node.Path,
                IsRuntimeDependency = node.IsRuntimeDependency
            });
        }

        _log?.Invoke("SUCCESS", $"Transitive analysis complete: {result.Count} hidden artifacts found after inspecting {processed} traversal paths.");
        return result;
    }

    private string GetCurrentVersion(
        DependencyItem dependency,
        IReadOnlyDictionary<string, string> currentManagedVersions,
        bool useMavenConflictResolution)
    {
        string requested = dependency.RequestedVersion.Trim();

        // Preserve Gradle's previous handling of explicitly requested versions. In Maven,
        // however, an unresolved property such as ${grpc.version} must fall back to the
        // effective project dependencyManagement version when one is available.
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (!useMavenConflictResolution || !requested.Contains("${", StringComparison.Ordinal) || IsUsableVersion(requested))
                return requested;
        }

        string ga = GetGa(dependency.Group, dependency.Artifact);
        if (currentManagedVersions.TryGetValue(ga, out string? managedVersion) &&
            (!useMavenConflictResolution || IsUsableVersion(managedVersion)))
            return managedVersion;

        if (useMavenConflictResolution)
            return IsUsableVersion(dependency.CurrentManagedVersion ?? "") ? dependency.CurrentManagedVersion! : "";

        return dependency.CurrentManagedVersion ?? "";
    }

    private string ResolveVersion(
        PomDependency dependency,
        IReadOnlyDictionary<string, string> currentManagedVersions,
        bool useMavenConflictResolution)
    {
        // Maven dependencyManagement applies to dependencies declared by the current
        // project, not arbitrary transitive dependencies declared by third-party POMs.
        // Their own effective dependencyManagement has already been applied in
        // ApplyDependencyManagement when their containing POM was loaded.
        if (!useMavenConflictResolution)
        {
            string ga = GetGa(dependency.Group, dependency.Artifact);
            if (currentManagedVersions.TryGetValue(ga, out string? projectManagedVersion) &&
                IsUsableVersion(projectManagedVersion))
                return projectManagedVersion;
        }

        return dependency.Version ?? "";
    }

    private async Task<PomModel> LoadPomModelAsync(
        string group,
        string artifact,
        string version,
        CancellationToken cancellationToken)
    {
        string coordinate = GetCoordinate(group, artifact, version);
        if (_modelCache.TryGetValue(coordinate, out PomModel? cached))
            return cached;

        if (!_loadingModels.Add(coordinate))
        {
            _log?.Invoke("WARN", $"POM inheritance/import cycle detected at {coordinate}; the repeated branch was ignored.");
            return PomModel.Empty;
        }

        try
        {
            _log?.Invoke("POM", $"Resolving POM {coordinate}");
            string xml = await _maven.GetPomAsync(group, artifact, version, cancellationToken);
            XDocument document = XDocument.Parse(xml);
            XElement? project = document.Root;
            if (project is null)
                throw new InvalidDataException($"POM {coordinate} has no project root element.");

            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var managed = new Dictionary<string, PomDependency>(StringComparer.OrdinalIgnoreCase);
            var dependencies = new Dictionary<string, PomDependency>(StringComparer.OrdinalIgnoreCase);

            XElement? parentElement = Child(project, "parent");
            PomModel? parentModel = null;
            string parentGroup = "";
            string parentArtifact = "";
            string parentVersion = "";

            if (parentElement is not null)
            {
                parentGroup = Value(parentElement, "groupId");
                parentArtifact = Value(parentElement, "artifactId");
                parentVersion = Value(parentElement, "version");

                if (IsUsableCoordinate(parentGroup) && IsUsableCoordinate(parentArtifact) && IsUsableVersion(parentVersion))
                {
                    try
                    {
                        parentModel = await LoadPomModelAsync(parentGroup, parentArtifact, parentVersion, cancellationToken);
                        Copy(parentModel.Properties, properties);
                        Copy(parentModel.ManagedDependencies, managed);
                        foreach ((string key, PomDependency inherited) in parentModel.Dependencies)
                            dependencies[key] = inherited;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke("WARN", $"Parent POM {parentGroup}:{parentArtifact}:{parentVersion} unavailable for {coordinate}: {ex.Message}");
                    }
                }
            }

            XElement? propertiesElement = Child(project, "properties");
            if (propertiesElement is not null)
            {
                foreach (XElement property in propertiesElement.Elements())
                    properties[property.Name.LocalName] = property.Value.Trim();
            }

            string projectGroup = Value(project, "groupId");
            string projectArtifact = Value(project, "artifactId");
            string projectVersion = Value(project, "version");
            if (projectGroup.Length == 0)
                projectGroup = parentGroup.Length > 0 ? parentGroup : group;
            if (projectArtifact.Length == 0)
                projectArtifact = artifact;
            if (projectVersion.Length == 0)
                projectVersion = parentVersion.Length > 0 ? parentVersion : version;

            properties["project.groupId"] = projectGroup;
            properties["pom.groupId"] = projectGroup;
            properties["project.artifactId"] = projectArtifact;
            properties["pom.artifactId"] = projectArtifact;
            properties["project.version"] = projectVersion;
            properties["pom.version"] = projectVersion;
            if (parentGroup.Length > 0)
            {
                properties["project.parent.groupId"] = parentGroup;
                properties["parent.groupId"] = parentGroup;
            }
            if (parentArtifact.Length > 0)
            {
                properties["project.parent.artifactId"] = parentArtifact;
                properties["parent.artifactId"] = parentArtifact;
            }
            if (parentVersion.Length > 0)
            {
                properties["project.parent.version"] = parentVersion;
                properties["parent.version"] = parentVersion;
            }

            ResolveAllProperties(properties);

            XElement? dependencyManagementElement = Child(project, "dependencyManagement");
            XElement? managedDependenciesElement = dependencyManagementElement is null
                ? null
                : Child(dependencyManagementElement, "dependencies");

            if (managedDependenciesElement is not null)
            {
                var importedManaged = new Dictionary<string, PomDependency>(StringComparer.OrdinalIgnoreCase);
                var localManaged = new List<PomDependency>();
                foreach (XElement dependencyElement in managedDependenciesElement.Elements().Where(item => item.Name.LocalName == "dependency"))
                {
                    PomDependency? dependency = ParseDependency(dependencyElement, properties);
                    if (dependency is null)
                        continue;

                    if (dependency.Type.Equals("pom", StringComparison.OrdinalIgnoreCase) &&
                        dependency.Scope.Equals("import", StringComparison.OrdinalIgnoreCase) &&
                        IsUsableVersion(dependency.Version ?? ""))
                    {
                        try
                        {
                            PomModel imported = await LoadPomModelAsync(
                                dependency.Group, dependency.Artifact, dependency.Version!, cancellationToken);
                            foreach ((string key, PomDependency value) in imported.ManagedDependencies)
                                importedManaged.TryAdd(key, value); // First imported BOM wins.
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _log?.Invoke("WARN", $"Imported BOM {GetCoordinate(dependency.Group, dependency.Artifact, dependency.Version!)} unavailable: {ex.Message}");
                        }
                    }
                    else
                    {
                        localManaged.Add(dependency);
                    }
                }

                // Imported BOM entries override inherited parent management. The first
                // imported BOM wins on duplicates; local entries override all imports.
                foreach ((string key, PomDependency value) in importedManaged)
                    managed[key] = value;
                foreach (PomDependency dependency in localManaged)
                {
                    if (managed.TryGetValue(dependency.ManagementKey, out PomDependency? inherited))
                        managed[dependency.ManagementKey] = MergeManagedDependency(inherited, dependency);
                    else
                        managed[dependency.ManagementKey] = dependency;
                }
            }

            XElement? dependenciesElement = Child(project, "dependencies");
            if (dependenciesElement is not null)
            {
                foreach (XElement dependencyElement in dependenciesElement.Elements().Where(item => item.Name.LocalName == "dependency"))
                {
                    PomDependency? dependency = ParseDependency(dependencyElement, properties);
                    if (dependency is not null)
                        dependencies[dependency.ManagementKey] = dependency;
                }
            }

            var model = new PomModel(properties, managed, dependencies);
            _modelCache[coordinate] = model;
            return model;
        }
        finally
        {
            _loadingModels.Remove(coordinate);
        }
    }

    private static PomDependency MergeManagedDependency(PomDependency inherited, PomDependency overriding) =>
        overriding with
        {
            Version = overriding.Version ?? inherited.Version,
            Scope = string.IsNullOrWhiteSpace(overriding.Scope) ? inherited.Scope : overriding.Scope,
            Optional = overriding.Optional || inherited.Optional,
            Exclusions = Union(inherited.Exclusions, overriding.Exclusions)
        };

    private static PomDependency ApplyDependencyManagement(
        PomDependency dependency,
        IReadOnlyDictionary<string, PomDependency> managedDependencies)
    {
        if (!managedDependencies.TryGetValue(dependency.ManagementKey, out PomDependency? managed))
            return dependency;

        return dependency with
        {
            Version = string.IsNullOrWhiteSpace(dependency.Version) ? managed.Version : dependency.Version,
            Scope = string.IsNullOrWhiteSpace(dependency.Scope) ? managed.Scope : dependency.Scope,
            Optional = dependency.Optional || managed.Optional,
            Exclusions = Union(dependency.Exclusions, managed.Exclusions)
        };
    }

    private static PomDependency? ParseDependency(XElement element, IReadOnlyDictionary<string, string> properties)
    {
        string group = ResolveProperties(Value(element, "groupId"), properties);
        string artifact = ResolveProperties(Value(element, "artifactId"), properties);
        if (!IsUsableCoordinate(group) || !IsUsableCoordinate(artifact))
            return null;

        string version = ResolveProperties(Value(element, "version"), properties);
        string scope = ResolveProperties(Value(element, "scope"), properties);
        string type = ResolveProperties(Value(element, "type"), properties);
        string classifier = ResolveProperties(Value(element, "classifier"), properties);
        string optionalText = ResolveProperties(Value(element, "optional"), properties);

        XElement? exclusionsElement = Child(element, "exclusions");
        var exclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (exclusionsElement is not null)
        {
            foreach (XElement exclusion in exclusionsElement.Elements().Where(item => item.Name.LocalName == "exclusion"))
            {
                string excludedGroup = ResolveProperties(Value(exclusion, "groupId"), properties);
                string excludedArtifact = ResolveProperties(Value(exclusion, "artifactId"), properties);
                if (excludedGroup.Length > 0 && excludedArtifact.Length > 0)
                    exclusions.Add(GetGa(excludedGroup, excludedArtifact));
            }
        }

        return new PomDependency(
            group,
            artifact,
            version.Length == 0 ? null : version,
            scope,
            type.Length == 0 ? "jar" : type,
            classifier,
            optionalText.Equals("true", StringComparison.OrdinalIgnoreCase),
            exclusions);
    }

    private static bool IsNonTransitiveScope(string scope) =>
        scope.Equals("test", StringComparison.OrdinalIgnoreCase) ||
        scope.Equals("provided", StringComparison.OrdinalIgnoreCase) ||
        scope.Equals("system", StringComparison.OrdinalIgnoreCase) ||
        scope.Equals("import", StringComparison.OrdinalIgnoreCase);

    private static bool IsExcluded(IReadOnlySet<string> exclusions, string group, string artifact)
    {
        foreach (string exclusion in exclusions)
        {
            string[] parts = exclusion.Split(':', 2);
            if (parts.Length != 2)
                continue;

            bool groupMatches = parts[0] == "*" || parts[0].Equals(group, StringComparison.OrdinalIgnoreCase);
            bool artifactMatches = parts[1] == "*" || parts[1].Equals(artifact, StringComparison.OrdinalIgnoreCase);
            if (groupMatches && artifactMatches)
                return true;
        }
        return false;
    }

    private static string ResolveProperties(string value, IReadOnlyDictionary<string, string> properties)
    {
        string result = value;
        for (int depth = 0; depth < 10; depth++)
        {
            bool replaced = false;
            result = Regex.Replace(result, @"\$\{(?<name>[^}]+)\}", match =>
            {
                string key = match.Groups["name"].Value;
                if (properties.TryGetValue(key, out string? replacement) &&
                    !replacement.Equals(match.Value, StringComparison.Ordinal))
                {
                    replaced = true;
                    return replacement;
                }
                return match.Value;
            });
            if (!replaced)
                break;
        }
        return result.Trim();
    }

    private static void ResolveAllProperties(Dictionary<string, string> properties)
    {
        foreach (string key in properties.Keys.ToList())
            properties[key] = ResolveProperties(properties[key], properties);
    }

    private static HashSet<string> Union(HashSet<string> first, HashSet<string> second)
    {
        var result = new HashSet<string>(first, StringComparer.OrdinalIgnoreCase);
        result.UnionWith(second);
        return result;
    }

    private static void Copy<T>(IReadOnlyDictionary<string, T> source, IDictionary<string, T> destination)
    {
        foreach ((string key, T value) in source)
            destination[key] = value;
    }

    private static XElement? Child(XElement element, string localName) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == localName);

    private static string Value(XElement element, string localName) => Child(element, localName)?.Value.Trim() ?? "";

    private static string GetGa(string group, string artifact) => $"{group}:{artifact}";
    private static string GetCoordinate(string group, string artifact, string version) => $"{group}:{artifact}:{version}";

    private static bool IsUsableCoordinate(string value) =>
        value.Length > 0 && !value.Contains("${", StringComparison.Ordinal) &&
        Regex.IsMatch(value, @"^[A-Za-z0-9_.+\-]+$");

    private static bool IsUsableVersion(string version) =>
        !string.IsNullOrWhiteSpace(version) &&
        !version.Contains("${", StringComparison.Ordinal) &&
        !version.Contains('$') &&
        !version.Contains('+') &&
        !version.Contains('[') && !version.Contains(']') &&
        !version.Contains('(') && !version.Contains(')') &&
        !version.Equals("latest.release", StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(version, @"^[A-Za-z0-9_.!\-]+$");

    private sealed record PomDependency(
        string Group,
        string Artifact,
        string? Version,
        string Scope,
        string Type,
        string Classifier,
        bool Optional,
        HashSet<string> Exclusions)
    {
        public string ManagementKey => $"{Group}:{Artifact}:{Type}:{Classifier}";
    }

    private sealed class PomModel(
        Dictionary<string, string> properties,
        Dictionary<string, PomDependency> managedDependencies,
        Dictionary<string, PomDependency> dependencies)
    {
        public static PomModel Empty => new(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, PomDependency>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, PomDependency>(StringComparer.OrdinalIgnoreCase));

        public Dictionary<string, string> Properties { get; } = properties;
        public Dictionary<string, PomDependency> ManagedDependencies { get; } = managedDependencies;
        public Dictionary<string, PomDependency> Dependencies { get; } = dependencies;
    }

    private sealed record TraversalNode(
        string Group,
        string Artifact,
        string Version,
        int Depth,
        string Path,
        HashSet<string> Exclusions,
        bool IsRuntimeDependency);

    private sealed class ResolvedNode(string group, string artifact, string version, string path, int depth, bool isRuntimeDependency)
    {
        public string Group { get; } = group;
        public string Artifact { get; } = artifact;
        public string Version { get; set; } = version;
        public string Path { get; set; } = path;
        public int Depth { get; set; } = depth;
        public bool IsRuntimeDependency { get; set; } = isRuntimeDependency;
    }

    private static class MavenVersionComparer
    {
        private static readonly Regex TokenRegex = new(@"\d+|[a-zA-Z]+", RegexOptions.Compiled);

        public static int Compare(string first, string second)
        {
            if (first.Equals(second, StringComparison.OrdinalIgnoreCase))
                return 0;

            string[] firstTokens = TokenRegex.Matches(first.ToLowerInvariant()).Cast<Match>().Select(match => match.Value).ToArray();
            string[] secondTokens = TokenRegex.Matches(second.ToLowerInvariant()).Cast<Match>().Select(match => match.Value).ToArray();
            int length = Math.Max(firstTokens.Length, secondTokens.Length);

            for (int index = 0; index < length; index++)
            {
                string left = index < firstTokens.Length ? firstTokens[index] : "0";
                string right = index < secondTokens.Length ? secondTokens[index] : "0";
                bool leftNumeric = long.TryParse(left, out long leftNumber);
                bool rightNumeric = long.TryParse(right, out long rightNumber);

                int comparison;
                if (leftNumeric && rightNumeric)
                    comparison = leftNumber.CompareTo(rightNumber);
                else if (leftNumeric != rightNumeric)
                    comparison = leftNumeric ? 1 : -1;
                else
                    comparison = CompareQualifier(left, right);

                if (comparison != 0)
                    return comparison;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(first, second);
        }

        private static int CompareQualifier(string left, string right)
        {
            int leftRank = QualifierRank(left);
            int rightRank = QualifierRank(right);
            if (leftRank != rightRank)
                return leftRank.CompareTo(rightRank);
            return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }

        private static int QualifierRank(string value) => value switch
        {
            "snapshot" => -5,
            "alpha" or "a" => -4,
            "beta" or "b" => -3,
            "milestone" or "m" => -2,
            "rc" or "cr" => -1,
            "final" or "ga" or "release" => 1,
            "sp" => 2,
            _ => 0
        };
    }
}
