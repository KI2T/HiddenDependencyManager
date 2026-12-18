using System.Diagnostics;
using System.Text.Json;

namespace HiddenDependencyManager.Services;

internal sealed class TrivyScanner
{
    public async Task<TrivyScanResult> ScanAndGenerateHtmlAsync(
        string trivyExecutable,
        string targetPath,
        string jsonPath,
        string htmlPath,
        string reportTitle,
        bool includeGradleDevelopmentDependencies,
        CancellationToken cancellationToken)
    {
        string workingDirectory = Directory.Exists(targetPath)
            ? targetPath
            : Path.GetDirectoryName(targetPath) ?? AppContext.BaseDirectory;

        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(htmlPath)!);

        var scanArguments = new List<string>
        {
            "fs",
            "--scanners", "vuln",
            "--format", "json",
            "--list-all-pkgs"
        };
        if (includeGradleDevelopmentDependencies)
            scanArguments.Add("--include-dev-deps");
        scanArguments.Add("--output");
        scanArguments.Add(jsonPath);
        scanArguments.Add(targetPath);

        ProcessResult scan = await RunTrivyAsync(
            trivyExecutable,
            workingDirectory,
            scanArguments,
            cancellationToken);

        if (!File.Exists(jsonPath))
            throw new InvalidOperationException(
                "Trivy completed without creating the JSON report. " + FormatProcessOutput(scan));

        TrivyScanData scanData = ReadScanData(jsonPath);

        try
        {
            await RunTrivyAsync(
                trivyExecutable,
                workingDirectory,
                [
                    "scan2html",
                    "generate",
                    "--scan2html-flags",
                    "--output", htmlPath,
                    "--report-title", reportTitle,
                    "--from", jsonPath
                ],
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The Trivy scan completed and JSON was saved, but scan2html could not generate the HTML report. JSON: {jsonPath}. Details: {ex.Message}", ex);
        }

        if (!File.Exists(htmlPath))
            throw new InvalidOperationException(
                $"scan2html completed without creating the HTML report. JSON is available at: {jsonPath}");

        return new TrivyScanResult(jsonPath, htmlPath, scanData.Packages, scanData.Findings);
    }

    private static async Task<ProcessResult> RunTrivyAsync(
        string executable,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Windows could not start the configured Trivy executable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Could not start Trivy executable '{executable}': {ex.Message}", ex);
        }

        Task<string> standardOutputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            try { await process.WaitForExitAsync(CancellationToken.None); }
            catch (InvalidOperationException) { }
            await Task.WhenAll(standardOutputTask, standardErrorTask);
            throw;
        }

        string standardOutput = await standardOutputTask;
        string standardError = await standardErrorTask;
        var result = new ProcessResult(process.ExitCode, standardOutput, standardError);
        if (result.ExitCode != 0)
        {
            string details = FormatProcessOutput(result);
            throw new InvalidOperationException(
                $"Trivy exited with code {result.ExitCode}." +
                (details.Length > 0 ? Environment.NewLine + details : " No diagnostic output was returned."));
        }

        return result;
    }

    private static string FormatProcessOutput(ProcessResult result)
    {
        string output = string.Join(
            Environment.NewLine,
            new[] { result.StandardError.Trim(), result.StandardOutput.Trim() }
                .Where(value => value.Length > 0));

        const int maximumLength = 6000;
        return output.Length <= maximumLength
            ? output
            : output[^maximumLength..];
    }

    private static TrivyScanData ReadScanData(string jsonPath)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));
        JsonElement root = document.RootElement;
        if (!TryGetProperty(root, "Results", out JsonElement results) || results.ValueKind != JsonValueKind.Array)
            return new TrivyScanData(Array.Empty<TrivyPackage>(), Array.Empty<TrivyVulnerabilityFinding>());

        var packages = new List<TrivyPackage>();
        var findings = new List<TrivyVulnerabilityFinding>();

        foreach (JsonElement result in results.EnumerateArray())
        {
            string? target = GetString(result, "Target");

            // --list-all-pkgs makes Trivy include packages without vulnerabilities.
            // This distinction is essential: absence from Vulnerabilities alone must not be interpreted as a clean package.
            if (TryGetProperty(result, "Packages", out JsonElement packageArray) && packageArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement package in packageArray.EnumerateArray())
                {
                    if (!TryReadMavenPackage(package, out TrivyPackage parsedPackage))
                        continue;

                    packages.Add(parsedPackage with { Target = target });
                }
            }

            if (!TryGetProperty(result, "Vulnerabilities", out JsonElement vulnerabilities) ||
                vulnerabilities.ValueKind != JsonValueKind.Array)
                continue;

            foreach (JsonElement vulnerability in vulnerabilities.EnumerateArray())
            {
                string vulnerabilityId = GetString(vulnerability, "VulnerabilityID", "VulnerabilityId") ?? "";
                if (vulnerabilityId.Length == 0)
                    continue;

                string? packageName = GetString(vulnerability, "PkgName", "PackageName");
                string? installedVersion = GetString(vulnerability, "InstalledVersion");
                if (string.IsNullOrWhiteSpace(installedVersion))
                    installedVersion = null;
                string? groupId = null;
                string? artifactId = null;
                string? version = installedVersion;

                if (TryGetProperty(vulnerability, "PkgIdentifier", out JsonElement identifier) &&
                    identifier.ValueKind == JsonValueKind.Object)
                {
                    string? purl = GetString(identifier, "PURL", "Purl");
                    if (!string.IsNullOrWhiteSpace(purl) && TryParseMavenPurl(purl, out string parsedGroup, out string parsedArtifact, out string? parsedVersion))
                    {
                        groupId = parsedGroup;
                        artifactId = parsedArtifact;
                        if (string.IsNullOrWhiteSpace(version))
                            version = parsedVersion;
                    }
                }

                if (string.IsNullOrWhiteSpace(artifactId) && TryParseMavenName(packageName, out string parsedNameGroup, out string parsedNameArtifact))
                {
                    groupId = parsedNameGroup;
                    artifactId = parsedNameArtifact;
                }
                else if (string.IsNullOrWhiteSpace(artifactId) && !string.IsNullOrWhiteSpace(packageName))
                {
                    artifactId = packageName;
                }

                if (string.IsNullOrWhiteSpace(artifactId))
                    continue;

                findings.Add(new TrivyVulnerabilityFinding(
                    groupId,
                    artifactId,
                    version,
                    vulnerabilityId,
                    GetString(vulnerability, "Severity") ?? "UNKNOWN",
                    target));
            }
        }

        return new TrivyScanData(
            packages
                .GroupBy(item => $"{item.GroupId}:{item.ArtifactId}:{item.Version}", StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList(),
            findings);
    }

    private static bool TryReadMavenPackage(JsonElement package, out TrivyPackage parsedPackage)
    {
        parsedPackage = null!;
        string? groupId = null;
        string? artifactId = null;
        string? version = null;

        if (TryGetProperty(package, "Identifier", out JsonElement identifier) && identifier.ValueKind == JsonValueKind.Object)
        {
            string? purl = GetString(identifier, "PURL", "Purl");
            if (!string.IsNullOrWhiteSpace(purl))
                TryParseMavenPurl(purl, out groupId, out artifactId, out version);
        }

        if (string.IsNullOrWhiteSpace(version))
            version = GetString(package, "Version", "InstalledVersion");

        string? name = GetString(package, "Name", "PkgName");
        string parsedGroup;
        string parsedArtifact;
        if ((string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(artifactId)) &&
            TryParseMavenName(name, out parsedGroup, out parsedArtifact))
        {
            if (string.IsNullOrWhiteSpace(groupId)) groupId = parsedGroup;
            if (string.IsNullOrWhiteSpace(artifactId)) artifactId = parsedArtifact;
        }

        // Some Trivy versions expose coordinates via ID/PkgID when a PURL is unavailable.
        string? packageId = GetString(package, "ID", "PkgID", "PackageID");
        if ((string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(artifactId)) &&
            TryParseMavenId(packageId, out parsedGroup, out parsedArtifact, out string? idVersion))
        {
            if (string.IsNullOrWhiteSpace(groupId)) groupId = parsedGroup;
            if (string.IsNullOrWhiteSpace(artifactId)) artifactId = parsedArtifact;
            if (string.IsNullOrWhiteSpace(version))
                version = idVersion;
        }

        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(artifactId))
            return false;

        parsedPackage = new TrivyPackage(groupId, artifactId, version, name ?? artifactId, null);
        return true;
    }

    private static bool TryParseMavenName(string? name, out string groupId, out string artifactId)
    {
        groupId = "";
        artifactId = "";
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string[] parts = name.Split(':');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return false;

        groupId = parts[0];
        artifactId = parts[1];
        return true;
    }

    private static bool TryParseMavenId(string? id, out string groupId, out string artifactId, out string? version)
    {
        groupId = "";
        artifactId = "";
        version = null;
        if (string.IsNullOrWhiteSpace(id))
            return false;

        string[] parts = id.Split(':');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return false;

        groupId = parts[0];
        artifactId = parts[1];
        if (parts.Length >= 3 && parts[2].Length > 0)
            version = parts[2];
        return true;
    }

    private static bool TryParseMavenPurl(string purl, out string groupId, out string artifactId, out string? version)
    {
        groupId = "";
        artifactId = "";
        version = null;

        const string prefix = "pkg:maven/";
        if (!purl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string coordinate = purl[prefix.Length..];
        int queryIndex = coordinate.IndexOfAny(new[] { '?', '#' });
        if (queryIndex >= 0)
            coordinate = coordinate[..queryIndex];

        int versionSeparator = coordinate.LastIndexOf('@');
        if (versionSeparator >= 0)
        {
            version = Uri.UnescapeDataString(coordinate[(versionSeparator + 1)..]);
            coordinate = coordinate[..versionSeparator];
        }

        int artifactSeparator = coordinate.LastIndexOf('/');
        if (artifactSeparator <= 0 || artifactSeparator >= coordinate.Length - 1)
            return false;

        groupId = Uri.UnescapeDataString(coordinate[..artifactSeparator]);
        artifactId = Uri.UnescapeDataString(coordinate[(artifactSeparator + 1)..]);
        return groupId.Length > 0 && artifactId.Length > 0;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (string name in names)
        {
            if (TryGetProperty(element, name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed record TrivyPackage(
    string GroupId,
    string ArtifactId,
    string? Version,
    string Name,
    string? Target);

internal sealed record TrivyVulnerabilityFinding(
    string? GroupId,
    string ArtifactId,
    string? InstalledVersion,
    string VulnerabilityId,
    string Severity,
    string? Target);

internal sealed record TrivyScanData(
    IReadOnlyList<TrivyPackage> Packages,
    IReadOnlyList<TrivyVulnerabilityFinding> Findings);

internal sealed record TrivyScanResult(
    string JsonPath,
    string HtmlPath,
    IReadOnlyList<TrivyPackage> Packages,
    IReadOnlyList<TrivyVulnerabilityFinding> Findings);
