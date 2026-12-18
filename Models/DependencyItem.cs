namespace HiddenDependencyManager.Models;

internal sealed class DependencyItem
{
    public required string Configuration { get; set; }
    public required string Group { get; init; }
    public required string Artifact { get; init; }
    public required string OriginalLine { get; set; }
    public int OriginalLineNumber { get; set; }
    public string Scope { get; set; } = "Explicit";
    public string? ResolutionPath { get; init; }
    public string RequestedVersion { get; set; } = "";
    public string SelectedVersion { get; set; } = "";
    public bool HasPendingChange { get; set; }
    public string? CurrentManagedVersion { get; set; }
    public string? BomVersion { get; set; }
    public string? MetadataError { get; set; }
    public string? ParseWarning { get; init; }
    public bool IsMavenPlugin { get; init; }
    public bool IsRuntimeDependency { get; set; } = true;
    public IReadOnlyList<string> MavenExclusions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AvailableVersions { get; set; } = Array.Empty<string>();
    public JavaCompatibilityResult? JavaCompatibility { get; set; }
    public bool JavaCompatibilityAnalyzed { get; set; }
    public string? JavaCompatibilityError { get; set; }
    public bool JavaArtifactFoundOnline { get; set; }
    public string CveDisplay { get; set; } = "—";
    public string CveTooltip { get; set; } = "No Trivy CVE scan has been run for this build file.";

    public bool IsUnverified => MetadataError is not null || ParseWarning is not null || BomVersion is null;
    public string ComparisonVersion
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SelectedVersion))
                return SelectedVersion;
            if (IsConcreteVersion(RequestedVersion))
                return RequestedVersion;
            return CurrentManagedVersion ?? string.Empty;
        }
    }
    public bool IsBomAligned => !string.IsNullOrWhiteSpace(BomVersion) &&
                                ComparisonVersion.Equals(BomVersion, StringComparison.OrdinalIgnoreCase);
    public bool IsDifferentFromBomVersion => !string.IsNullOrWhiteSpace(BomVersion) &&
                                             !string.IsNullOrWhiteSpace(ComparisonVersion) &&
                                             !ComparisonVersion.Equals(BomVersion, StringComparison.OrdinalIgnoreCase);

    private static bool IsConcreteVersion(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !value.Contains("${", StringComparison.Ordinal) &&
        !value.Contains('+') && !value.Contains('[') && !value.Contains(']') &&
        !value.Equals("latest.release", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("latest.integration", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("latest", StringComparison.OrdinalIgnoreCase);

    public string CurrentVersion => !string.IsNullOrWhiteSpace(RequestedVersion) &&
                                    !RequestedVersion.Contains('$') && !RequestedVersion.Contains('+') &&
                                    !RequestedVersion.Contains('[') && !RequestedVersion.Contains(']') &&
                                    !RequestedVersion.Equals("latest.release", StringComparison.OrdinalIgnoreCase)
        ? RequestedVersion
        : !string.IsNullOrWhiteSpace(CurrentManagedVersion) ? CurrentManagedVersion! :
            !string.IsNullOrWhiteSpace(RequestedVersion) ? "(variable / range)" : "(not specified)";

    public string DisplayArtifact => Artifact;
    public string DisplayScope => BomVersion is null ? Scope + " (not in Boot BOM)" : Scope;


}

internal sealed class VersionOption
{
    public required string Version { get; init; }
    public bool IsBomPreferred { get; init; }
    public string Display => IsBomPreferred ? Version + "   ★ Spring Boot BOM" : Version;
}

internal sealed class BuildFileAnalysis
{
    public string FilePath { get; init; } = "";
    public bool IsMavenPom { get; init; }
    public Dictionary<string, string> ManagedVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? MavenParentGroupId { get; init; }
    public string? MavenParentArtifactId { get; init; }
    public string? MavenParentVersion { get; init; }
    public List<MavenBomImport> ImportedMavenBoms { get; init; } = [];
    public string? SpringBootVersion { get; init; }
    public bool HasSpringBootBomManagement { get; init; }
    public Dictionary<string, string> PropertyOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DependencyItem> Dependencies { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

internal sealed record MavenBomImport(string Group, string Artifact, string Version);
