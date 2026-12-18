using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HiddenDependencyManager.Models;

namespace HiddenDependencyManager.Services;

/// <summary>Reads Maven POM declarations without invoking Maven, Java, plugins, or project code.</summary>
internal static class PomFileParser
{
    public static BuildFileAnalysis Parse(string filePath, string text)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var stringReader = new StringReader(text);
        using XmlReader reader = XmlReader.Create(stringReader, settings);
        XDocument document = XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        XElement project = document.Root ?? throw new InvalidDataException("pom.xml has no root project element.");
        if (project.Name.LocalName != "project")
            throw new InvalidDataException("The selected XML file is not a Maven project POM (expected <project> root element).");

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        XElement? propertiesElement = Child(project, "properties");
        if (propertiesElement is not null)
            foreach (XElement property in propertiesElement.Elements())
                properties[property.Name.LocalName] = property.Value.Trim();

        XElement? parent = Child(project, "parent");
        string parentGroup = Resolve(Value(parent, "groupId"), properties);
        string parentArtifact = Resolve(Value(parent, "artifactId"), properties);
        string parentVersion = Resolve(Value(parent, "version"), properties);
        string projectVersion = Resolve(Value(project, "version"), properties);
        string projectGroup = Resolve(Value(project, "groupId"), properties);
        if (projectGroup.Length == 0) projectGroup = parentGroup;
        if (projectVersion.Length == 0) projectVersion = parentVersion;
        properties["project.version"] = projectVersion;
        properties["pom.version"] = projectVersion;
        properties["project.groupId"] = projectGroup;
        properties["pom.groupId"] = projectGroup;
        if (parentVersion.Length > 0)
        {
            properties["parent.version"] = parentVersion;
            properties["project.parent.version"] = parentVersion;
        }
        ResolveAllProperties(properties);

        var managedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var importedBoms = new List<MavenBomImport>();
        var warnings = new List<string>();
        XElement? dependencyManagement = Child(Child(project, "dependencyManagement"), "dependencies");
        if (dependencyManagement is not null)
        {
            foreach (XElement dependency in dependencyManagement.Elements().Where(e => e.Name.LocalName == "dependency"))
            {
                AddManagedVersion(dependency, properties, managedVersions);

                string type = Resolve(Value(dependency, "type"), properties);
                string scope = Resolve(Value(dependency, "scope"), properties);
                if (type.Equals("pom", StringComparison.OrdinalIgnoreCase) &&
                    scope.Equals("import", StringComparison.OrdinalIgnoreCase))
                {
                    string importGroup = Resolve(Value(dependency, "groupId"), properties);
                    string importArtifact = Resolve(Value(dependency, "artifactId"), properties);
                    string importVersion = Resolve(Value(dependency, "version"), properties);
                    if (importGroup.Length > 0 && importArtifact.Length > 0 && importVersion.Length > 0 &&
                        !importGroup.Contains("${", StringComparison.Ordinal) &&
                        !importArtifact.Contains("${", StringComparison.Ordinal) &&
                        !importVersion.Contains("${", StringComparison.Ordinal))
                    {
                        importedBoms.Add(new MavenBomImport(importGroup, importArtifact, importVersion));
                    }
                    else
                    {
                        warnings.Add($"Line {Line(dependency)}: imported BOM has unresolved groupId, artifactId, or version and will not be resolved.");
                    }
                }
            }
        }

        var pluginManagedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        XElement? pluginManagement = Child(Child(Child(project, "build"), "pluginManagement"), "plugins");
        if (pluginManagement is not null)
            foreach (XElement plugin in pluginManagement.Elements().Where(e => e.Name.LocalName == "plugin"))
            {
                string pluginGroup = Resolve(Value(plugin, "groupId"), properties);
                if (pluginGroup.Length == 0) pluginGroup = "org.apache.maven.plugins";
                string pluginArtifact = Resolve(Value(plugin, "artifactId"), properties);
                string pluginVersion = Resolve(Value(plugin, "version"), properties);
                if (pluginArtifact.Length > 0 && pluginVersion.Length > 0 && !pluginVersion.Contains("${", StringComparison.Ordinal))
                    pluginManagedVersions[$"{pluginGroup}:{pluginArtifact}"] = pluginVersion;
            }

        string? bootVersion = null;
        bool hasBootManagement = false;
        if (parentArtifact.Equals("spring-boot-starter-parent", StringComparison.OrdinalIgnoreCase) && parentGroup == "org.springframework.boot")
        {
            bootVersion = parentVersion;
            hasBootManagement = true;
        }
        if (dependencyManagement is not null)
        {
            foreach (XElement dependency in dependencyManagement.Elements().Where(e => e.Name.LocalName == "dependency"))
            {
                string group = Resolve(Value(dependency, "groupId"), properties);
                string artifact = Resolve(Value(dependency, "artifactId"), properties);
                if (group == "org.springframework.boot" && artifact == "spring-boot-dependencies")
                {
                    bootVersion = Resolve(Value(dependency, "version"), properties);
                    hasBootManagement = true;
                    break;
                }
            }
        }

        var dependencies = new List<DependencyItem>();
        XElement? directDependencies = Child(project, "dependencies");
        if (directDependencies is not null)
            foreach (XElement element in directDependencies.Elements().Where(e => e.Name.LocalName == "dependency"))
                AddItem(element, false, properties, managedVersions, dependencies, warnings);

        XElement? buildPlugins = Child(Child(project, "build"), "plugins");
        if (buildPlugins is not null)
            foreach (XElement element in buildPlugins.Elements().Where(e => e.Name.LocalName == "plugin"))
                AddItem(element, true, properties, pluginManagedVersions, dependencies, warnings);

        return new BuildFileAnalysis
        {
            FilePath = Path.GetFullPath(filePath),
            IsMavenPom = true,
            MavenParentGroupId = parentGroup,
            MavenParentArtifactId = parentArtifact,
            MavenParentVersion = parentVersion,
            ImportedMavenBoms = importedBoms,
            SpringBootVersion = bootVersion,
            HasSpringBootBomManagement = hasBootManagement,
            PropertyOverrides = properties
                .Where(pair => !IsMavenModelProperty(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            ManagedVersions = managedVersions,
            Dependencies = dependencies,
            Warnings = warnings
        };
    }

    private static void AddManagedVersion(XElement element, IReadOnlyDictionary<string, string> properties, IDictionary<string, string> result)
    {
        string type = Resolve(Value(element, "type"), properties);
        string scope = Resolve(Value(element, "scope"), properties);
        if (type.Equals("pom", StringComparison.OrdinalIgnoreCase) && scope.Equals("import", StringComparison.OrdinalIgnoreCase))
            return;

        string group = Resolve(Value(element, "groupId"), properties);
        string artifact = Resolve(Value(element, "artifactId"), properties);
        string version = Resolve(Value(element, "version"), properties);
        if (group.Length > 0 && artifact.Length > 0 && version.Length > 0 && !version.Contains("${", StringComparison.Ordinal))
            result[$"{group}:{artifact}"] = version;
    }

    private static void AddItem(XElement element, bool isPlugin, IReadOnlyDictionary<string, string> properties,
        IReadOnlyDictionary<string, string> managed, ICollection<DependencyItem> output, ICollection<string> warnings)
    {
        string group = Resolve(Value(element, "groupId"), properties);
        if (group.Length == 0 && isPlugin) group = "org.apache.maven.plugins";
        string artifact = Resolve(Value(element, "artifactId"), properties);
        if (group.Length == 0 || artifact.Length == 0)
        {
            warnings.Add($"Line {Line(element)}: {(isPlugin ? "plugin" : "dependency")} is missing groupId or artifactId and was skipped.");
            return;
        }

        string rawVersion = Value(element, "version");
        string requestedVersion = Resolve(rawVersion, properties);
        string mavenScope = Resolve(Value(element, "scope"), properties);
        string? warning = null;
        if (requestedVersion.Contains("${", StringComparison.Ordinal))
        {
            warning = $"Version expression '{rawVersion}' could not be resolved from pom.xml properties.";
            warnings.Add($"Line {Line(element)}: {warning}");
            requestedVersion = rawVersion;
        }
        managed.TryGetValue($"{group}:{artifact}", out string? managedVersion);
        string? effectiveManaged = string.IsNullOrWhiteSpace(rawVersion) ? managedVersion : null;
        string xml = element.ToString(SaveOptions.DisableFormatting);
        output.Add(new DependencyItem
        {
            Configuration = isPlugin ? "Maven plugin" : "Maven dependency",
            Group = group,
            Artifact = artifact,
            RequestedVersion = requestedVersion,
            CurrentManagedVersion = effectiveManaged,
            OriginalLine = xml,
            OriginalLineNumber = Line(element),
            Scope = isPlugin ? "Plugin" : (mavenScope.Length == 0 || mavenScope.Equals("compile", StringComparison.OrdinalIgnoreCase) ? "Explicit" : $"Explicit ({mavenScope})"),
            IsMavenPlugin = isPlugin,
            IsRuntimeDependency = isPlugin || !mavenScope.Equals("test", StringComparison.OrdinalIgnoreCase),
            MavenExclusions = ReadExclusions(element, properties),
            ParseWarning = warning
        });
    }

    private static IReadOnlyList<string> ReadExclusions(XElement element, IReadOnlyDictionary<string, string> properties)
    {
        XElement? exclusionsElement = Child(element, "exclusions");
        if (exclusionsElement is null) return Array.Empty<string>();

        var result = new List<string>();
        foreach (XElement exclusion in exclusionsElement.Elements().Where(item => item.Name.LocalName == "exclusion"))
        {
            string group = Resolve(Value(exclusion, "groupId"), properties);
            string artifact = Resolve(Value(exclusion, "artifactId"), properties);
            if (group.Length > 0 && artifact.Length > 0)
                result.Add($"{group}:{artifact}");
        }
        return result;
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

    private static int Line(XElement element) => (element as IXmlLineInfo)?.HasLineInfo() == true ? ((IXmlLineInfo)element).LineNumber : 0;
    private static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
    private static string Value(XElement? element, string name) => Child(element, name)?.Value.Trim() ?? "";

    private static string Resolve(string value, IReadOnlyDictionary<string, string> properties)
    {
        string current = value;
        for (int i = 0; i < 10; i++)
        {
            string next = Regex.Replace(current, @"\$\{(?<name>[^}]+)\}", m =>
                properties.TryGetValue(m.Groups["name"].Value, out string? replacement) ? replacement : m.Value);
            if (next == current) break;
            current = next;
        }
        return current;
    }

    private static void ResolveAllProperties(Dictionary<string, string> properties)
    {
        foreach (string key in properties.Keys.ToList())
            properties[key] = Resolve(properties[key], properties);
    }
}
