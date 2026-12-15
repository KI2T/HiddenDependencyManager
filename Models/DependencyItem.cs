using System.Text.RegularExpressions;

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

    public bool IsUnverified => MetadataError is not null || ParseWarning is not null || BomVersion is null;
    private string ComparisonVersion => !string.IsNullOrWhiteSpace(RequestedVersion) ? RequestedVersion : CurrentManagedVersion ?? "";
    public bool IsIncompatibleWithBom => CompareReleaseLine(ComparisonVersion, BomVersion) == -1;
    public bool IsOlderPatchThanBom => CompareReleaseLine(ComparisonVersion, BomVersion) == 1;

    public string CurrentVersion => !string.IsNullOrWhiteSpace(RequestedVersion) &&
                                    !RequestedVersion.Contains('$') && !RequestedVersion.Contains('+') &&
                                    !RequestedVersion.Contains('[') && !RequestedVersion.Contains(']') &&
                                    !RequestedVersion.Equals("latest.release", StringComparison.OrdinalIgnoreCase)
        ? RequestedVersion
        : !string.IsNullOrWhiteSpace(CurrentManagedVersion) ? CurrentManagedVersion! :
            !string.IsNullOrWhiteSpace(RequestedVersion) ? "(variable / range)" : "(not specified)";

    public string DisplayArtifact => Artifact;
    public string DisplayScope => BomVersion is null ? Scope + " (not in BOM)" : Scope;

    // -1: different major/minor release line; 1: same line but lower patch; 0: no conflict detected.
    private static int CompareReleaseLine(string requested, string? bom)
    {
        if (string.IsNullOrWhiteSpace(requested) || string.IsNullOrWhiteSpace(bom))
            return 0;
        Match requestedMatch = Regex.Match(requested, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$");
        Match bomMatch = Regex.Match(bom, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$");
        if (!requestedMatch.Success || !bomMatch.Success)
            return 0;
        int requestedMajor = int.Parse(requestedMatch.Groups["major"].Value);
        int requestedMinor = int.Parse(requestedMatch.Groups["minor"].Value);
        int bomMajor = int.Parse(bomMatch.Groups["major"].Value);
        int bomMinor = int.Parse(bomMatch.Groups["minor"].Value);
        if (requestedMajor != bomMajor || requestedMinor != bomMinor)
            return -1;
        return int.Parse(requestedMatch.Groups["patch"].Value) < int.Parse(bomMatch.Groups["patch"].Value) ? 1 : 0;
    }
}

internal sealed class VersionOption
{
    public required string Version { get; init; }
    public bool IsBomPreferred { get; init; }
    public string Display => IsBomPreferred ? Version + "   ★ BOM" : Version;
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
