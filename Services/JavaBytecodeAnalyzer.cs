using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;
using HiddenDependencyManager.Models;

namespace HiddenDependencyManager.Services;

/// <summary>
/// Inspects class-file headers in a JAR. It does not load classes or execute Java code.
/// Multi-Release JAR overlays are considered only when the manifest declares them.
/// </summary>
internal static class JavaBytecodeAnalyzer
{
    private const int ClassFileMagic = unchecked((int)0xCAFEBABE);
    private static readonly Regex MultiReleasePath = new(
        @"^META-INF/versions/(?<version>\d+)/(?<path>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static JavaCompatibilityResult Analyze(byte[] jarBytes, int buildJdk, int targetRuntime)
    {
        using var memory = new MemoryStream(jarBytes, writable: false);
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
        bool isMultiRelease = IsMultiReleaseJar(archive);
        var entries = new List<ClassEntry>();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string fullName = entry.FullName.Replace('\\', '/');
            if (!fullName.EndsWith(".class", StringComparison.OrdinalIgnoreCase))
                continue;

            int? multiReleaseVersion = null;
            string classPath = fullName;
            Match versionedMatch = MultiReleasePath.Match(fullName);
            if (versionedMatch.Success)
            {
                if (!isMultiRelease || !int.TryParse(versionedMatch.Groups["version"].Value, out int parsedVersion) || parsedVersion < 9)
                    continue;
                multiReleaseVersion = parsedVersion;
                classPath = versionedMatch.Groups["path"].Value;
            }

            int? major = ReadClassFileMajor(entry);
            if (major is not null)
                entries.Add(new ClassEntry(major.Value, multiReleaseVersion, classPath,
                    classPath.Equals("module-info.class", StringComparison.OrdinalIgnoreCase)));
        }

        if (entries.Count == 0)
            return new JavaCompatibilityResult(null, null, null, null, 0, null);

        List<ClassEntry> baseClasses = entries.Where(entry => entry.MultiReleaseVersion is null && !entry.IsModuleDescriptor).ToList();
        int? minimumMajor;
        int? minimumJava;
        if (baseClasses.Count > 0)
        {
            minimumMajor = baseClasses.Max(entry => entry.MajorVersion);
            minimumJava = ToJavaFeatureVersion(minimumMajor.Value);
        }
        else if (entries.Any(entry => entry.MultiReleaseVersion is not null))
        {
            // Unusual JAR containing only versioned classes: use its earliest usable overlay.
            int earliestOverlay = entries.Where(entry => entry.MultiReleaseVersion is not null)
                .Min(entry => entry.MultiReleaseVersion!.Value);
            List<ClassEntry> earliest = entries.Where(entry => entry.MultiReleaseVersion == earliestOverlay).ToList();
            minimumMajor = earliest.Count == 0 ? null : earliest.Max(entry => entry.MajorVersion);
            minimumJava = minimumMajor is null ? earliestOverlay : Math.Max(earliestOverlay, ToJavaFeatureVersion(minimumMajor.Value));
        }
        else
        {
            // A JAR containing only module-info.class still requires Java 9+ to use its module descriptor.
            minimumMajor = entries.Max(entry => entry.MajorVersion);
            minimumJava = Math.Max(9, ToJavaFeatureVersion(minimumMajor.Value));
        }

        int? buildRequired = GetRequiredJava(entries, buildJdk);
        int? runtimeRequired = GetRequiredJava(entries, targetRuntime);
        return new JavaCompatibilityResult(minimumJava, minimumMajor, buildRequired, runtimeRequired, entries.Count, null);
    }

    private static int? GetRequiredJava(IReadOnlyList<ClassEntry> entries, int selectedJava)
    {
        // A non-standard MR-JAR with no base classes cannot be used before its first overlay.
        bool hasBaseClasses = entries.Any(entry => entry.MultiReleaseVersion is null && !entry.IsModuleDescriptor);
        if (!hasBaseClasses)
        {
            int? firstOverlay = entries.Where(entry => entry.MultiReleaseVersion is not null)
                .Select(entry => (int?)entry.MultiReleaseVersion!.Value)
                .Min();
            if (firstOverlay is int minimumOverlay && selectedJava < minimumOverlay)
                return minimumOverlay;
        }

        // For each class path, a Multi-Release JAR exposes only the highest overlay
        // whose version is <= the running Java feature version.
        IEnumerable<ClassEntry> activeEntries = entries
            .Where(entry => entry.MultiReleaseVersion is null || entry.MultiReleaseVersion.Value <= selectedJava)
            .GroupBy(entry => entry.ClassPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(entry => entry.MultiReleaseVersion ?? 0).First());

        int? maximumFeatureVersion = null;
        foreach (ClassEntry entry in activeEntries)
        {
            if (entry.IsModuleDescriptor && selectedJava < 9)
                continue;

            int required = ToJavaFeatureVersion(entry.MajorVersion);
            maximumFeatureVersion = maximumFeatureVersion is null
                ? required
                : Math.Max(maximumFeatureVersion.Value, required);
        }
        return maximumFeatureVersion;
    }

    private static int? ReadClassFileMajor(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        Span<byte> header = stackalloc byte[8];
        int read = 0;
        while (read < header.Length)
        {
            int count = stream.Read(header[read..]);
            if (count == 0)
                return null;
            read += count;
        }

        if (BinaryPrimitives.ReadInt32BigEndian(header[..4]) != ClassFileMagic)
            return null;
        int major = BinaryPrimitives.ReadUInt16BigEndian(header[6..8]);
        return major >= 45 ? major : null;
    }

    private static bool IsMultiReleaseJar(ZipArchive archive)
    {
        ZipArchiveEntry? manifest = archive.Entries.FirstOrDefault(entry =>
            entry.FullName.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));
        if (manifest is null)
            return false;

        using Stream stream = manifest.Open();
        using var reader = new StreamReader(stream);
        string text = reader.ReadToEnd();
        return Regex.IsMatch(text, @"(?im)^Multi-Release:\s*true\s*$");
    }

    private static int ToJavaFeatureVersion(int classFileMajor) => classFileMajor == 45 ? 1 : classFileMajor - 44;

    private sealed record ClassEntry(int MajorVersion, int? MultiReleaseVersion, string ClassPath, bool IsModuleDescriptor);
}
