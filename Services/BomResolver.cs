using System.Text.RegularExpressions;
using System.Xml.Linq;
using HiddenDependencyManager.Models;

namespace HiddenDependencyManager.Services;

internal sealed class BomResolver
{
    private readonly MavenCentralClient _maven;
    private readonly Action<string, string>? _log;
    private readonly Dictionary<string, Dictionary<string, string>> _resolvedPomCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _pomPropertiesCache = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string> _activePropertyOverrides = new Dictionary<string, string>();

    public BomResolver(MavenCentralClient maven, Action<string, string>? log = null)
    {
        _maven = maven;
        _log = log;
    }

    /// <summary>
    /// Resolves the effective dependencyManagement entries declared by a Maven project:
    /// inherited parent management, imported BOMs, and direct entries in the selected POM.
    /// Direct entries in the project POM take precedence over inherited/imported entries.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveMavenProjectManagedVersionsAsync(
        BuildFileAnalysis analysis,
        CancellationToken cancellationToken)
    {
        _resolvedPomCache.Clear();
        _pomPropertiesCache.Clear();
        _activePropertyOverrides = analysis.PropertyOverrides;

        var managed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(analysis.MavenParentGroupId) &&
            !string.IsNullOrWhiteSpace(analysis.MavenParentArtifactId) &&
            !string.IsNullOrWhiteSpace(analysis.MavenParentVersion))
        {
            string parentCoordinate = $"{analysis.MavenParentGroupId}:{analysis.MavenParentArtifactId}:{analysis.MavenParentVersion}";
            try
            {
                _log?.Invoke("INFO", $"Resolving Maven parent dependencyManagement: {parentCoordinate}");
                Dictionary<string, string> inherited = await ResolvePomAsync(
                    analysis.MavenParentGroupId!, analysis.MavenParentArtifactId!, analysis.MavenParentVersion!, visited, cancellationToken);
                Copy(inherited, managed);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", $"Could not resolve parent dependencyManagement from {parentCoordinate}: {ex.Message}");
            }
        }

        var importedByProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (MavenBomImport import in analysis.ImportedMavenBoms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string coordinate = $"{import.Group}:{import.Artifact}:{import.Version}";
            try
            {
                _log?.Invoke("INFO", $"Resolving imported Maven BOM: {coordinate}");
                Dictionary<string, string> imported = await ResolvePomAsync(
                    import.Group, import.Artifact, import.Version, visited, cancellationToken);
                foreach ((string key, string value) in imported)
                    importedByProject.TryAdd(key, value); // First imported BOM wins on duplicate coordinates.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", $"Could not resolve imported BOM {coordinate}: {ex.Message}");
            }
        }
        Copy(importedByProject, managed); // Project imports override inherited parent management.

        // The project's own dependencyManagement entries have the highest precedence.
        foreach ((string coordinate, string version) in analysis.ManagedVersions)
            managed[coordinate] = version;

        _log?.Invoke("SUCCESS", $"Resolved {managed.Count:N0} effective Maven dependencyManagement versions.");
        return managed;
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveSpringBootBomAsync(
        string bootVersion,
        IReadOnlyDictionary<string, string> propertyOverrides,
        CancellationToken cancellationToken)
    {
        // Resolved POMs depend on property overrides, so keep this in-memory cache scoped to one analysis.
        _resolvedPomCache.Clear();
        _pomPropertiesCache.Clear();
        _activePropertyOverrides = propertyOverrides;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return await ResolvePomAsync("org.springframework.boot", "spring-boot-dependencies", bootVersion, visited, cancellationToken);
    }

    private async Task<Dictionary<string, string>> ResolvePomAsync(
        string group,
        string artifact,
        string version,
        HashSet<string> visited,
        CancellationToken cancellationToken)
    {
        string coordinate = $"{group}:{artifact}:{version}";
        if (_resolvedPomCache.TryGetValue(coordinate, out Dictionary<string, string>? cached))
            return new Dictionary<string, string>(cached, StringComparer.OrdinalIgnoreCase);
        if (!visited.Add(coordinate))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string pomText = await _maven.GetPomAsync(group, artifact, version, cancellationToken);
        XDocument document = XDocument.Parse(pomText);
        XElement? project = document.Root;
        if (project is null)
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var managed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        XElement? parent = Child(project, "parent");
        if (parent is not null)
        {
            string parentGroup = Value(parent, "groupId");
            string parentArtifact = Value(parent, "artifactId");
            string parentVersion = Value(parent, "version");
            if (parentGroup.Length > 0 && parentArtifact.Length > 0 && parentVersion.Length > 0)
            {
                try
                {
                    Dictionary<string, string> parentManaged = await ResolvePomAsync(parentGroup, parentArtifact, parentVersion, visited, cancellationToken);
                    foreach (var pair in parentManaged)
                        managed[pair.Key] = pair.Value;
                    string parentCoordinate = $"{parentGroup}:{parentArtifact}:{parentVersion}";
                    if (_pomPropertiesCache.TryGetValue(parentCoordinate, out Dictionary<string, string>? parentProperties))
                    {
                        foreach (var pair in parentProperties)
                            properties[pair.Key] = pair.Value;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log?.Invoke("WARN", $"Parent POM {parentGroup}:{parentArtifact}:{parentVersion} could not be resolved: {ex.Message}");
                }
            }
        }

        XElement? propertiesElement = Child(project, "properties");
        if (propertiesElement is not null)
        {
            foreach (XElement property in propertiesElement.Elements())
                properties[property.Name.LocalName] = property.Value.Trim();
        }

        string projectVersion = Value(project, "version");
        string projectGroup = Value(project, "groupId");
        if (projectGroup.Length == 0 && parent is not null)
            projectGroup = Value(parent, "groupId");
        if (projectVersion.Length == 0 && parent is not null)
            projectVersion = Value(parent, "version");
        properties["project.version"] = projectVersion;
        properties["pom.version"] = projectVersion;
        properties["project.groupId"] = projectGroup;
        properties["pom.groupId"] = projectGroup;
        if (parent is not null)
        {
            properties["parent.version"] = Value(parent, "version");
            properties["project.parent.version"] = Value(parent, "version");
        }

        // Resolve property values after the current POM has been read.
        foreach ((string key, string value) in _activePropertyOverrides)
        {
            // Maven model aliases describe the POM currently being resolved, not user
            // overrides for a BOM. Applying the consuming project's project.version here
            // would replace the BOM's own version (for example 4.0.10 with 1.1.4).
            if (IsMavenModelProperty(key))
                continue;

            if (properties.ContainsKey(key))
                properties[key] = value;
        }

        foreach (string key in properties.Keys.ToList())
            properties[key] = ResolveProperties(properties[key], properties, projectVersion, 0);

        XElement? dependencyManagement = Child(project, "dependencyManagement");
        XElement? dependencies = dependencyManagement is null ? null : Child(dependencyManagement, "dependencies");
        if (dependencies is not null)
        {
            var importedManaged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var normalDependencies = new List<(string Group, string Artifact, string Version)>();
            foreach (XElement dependency in dependencies.Elements().Where(element => element.Name.LocalName == "dependency"))
            {
                string depGroup = ResolveProperties(Value(dependency, "groupId"), properties, projectVersion, 0);
                string depArtifact = ResolveProperties(Value(dependency, "artifactId"), properties, projectVersion, 0);
                string depVersion = ResolveProperties(Value(dependency, "version"), properties, projectVersion, 0);
                string type = Value(dependency, "type");
                string scope = Value(dependency, "scope");
                if (depGroup.Length == 0 || depArtifact.Length == 0 || depVersion.Length == 0 || depVersion.Contains("${", StringComparison.Ordinal))
                    continue;

                if (type.Equals("pom", StringComparison.OrdinalIgnoreCase) && scope.Equals("import", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Dictionary<string, string> imported = await ResolvePomAsync(depGroup, depArtifact, depVersion, visited, cancellationToken);
                        foreach (var pair in imported)
                            importedManaged.TryAdd(pair.Key, pair.Value); // First imported BOM wins.
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke("WARN", $"Imported BOM {depGroup}:{depArtifact}:{depVersion} could not be resolved: {ex.Message}");
                    }
                }
                else
                {
                    normalDependencies.Add((depGroup, depArtifact, depVersion));
                }
            }

            // Imported BOMs override parent management. The first imported BOM wins when
            // multiple imports manage the same artifact; local entries override all imports.
            foreach (var pair in importedManaged)
                managed[pair.Key] = pair.Value;
            foreach (var entry in normalDependencies)
                managed[$"{entry.Group}:{entry.Artifact}"] = entry.Version;
        }

        _pomPropertiesCache[coordinate] = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
        _resolvedPomCache[coordinate] = new Dictionary<string, string>(managed, StringComparer.OrdinalIgnoreCase);
        return managed;
    }

    private static bool IsMavenModelProperty(string key) =>
        key.Equals("basedir", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("project", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("pom", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("project.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("pom.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("parent.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("maven.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("settings.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("env.", StringComparison.OrdinalIgnoreCase);

    private static string ResolveProperties(string value, IReadOnlyDictionary<string, string> properties, string projectVersion, int depth)
    {
        if (depth > 8 || string.IsNullOrEmpty(value))
            return value;
        return Regex.Replace(value, @"\$\{(?<key>[^}]+)\}", match =>
        {
            string key = match.Groups["key"].Value;
            if (properties.TryGetValue(key, out string? replacement) && replacement != value)
                return ResolveProperties(replacement, properties, projectVersion, depth + 1);
            if (key is "project.version" or "pom.version")
                return projectVersion;
            return match.Value;
        });
    }

    private static void Copy(IReadOnlyDictionary<string, string> source, IDictionary<string, string> destination)
    {
        foreach ((string key, string value) in source)
            destination[key] = value;
    }

    private static XElement? Child(XElement element, string localName) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == localName);

    private static string Value(XElement element, string localName) => Child(element, localName)?.Value.Trim() ?? "";
}
