namespace HiddenDependencyManager.Models;

internal sealed record JavaCompatibilityResult(
    int? MinimumJavaVersion,
    int? MinimumClassFileVersion,
    int? BuildJdkRequiredVersion,
    int? TargetRuntimeRequiredVersion,
    int ClassCount,
    string? Error)
{
    public bool HasClassFiles => ClassCount > 0;

    public string CompatibleJavaDisplay => Error is not null
        ? "Unknown"
        : !HasClassFiles
            ? "Unknown"
            : $"Java {MinimumJavaVersion}, ver. {MinimumClassFileVersion}";
}
