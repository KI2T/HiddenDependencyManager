using System.Net;
using System.Xml.Linq;
using HiddenDependencyManager.Storage;

namespace HiddenDependencyManager.Services;

internal sealed class MavenCentralClient : IDisposable
{
    private const string BaseUrl = "https://repo.maven.apache.org/maven2";
    private static readonly TimeSpan MetadataCacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan PomCacheLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan JarCacheLifetime = TimeSpan.FromDays(30);
    private readonly HttpClient _httpClient;
    private readonly HttpCache _cache;
    private readonly Action<string, string>? _log;

    public MavenCentralClient(HttpCache cache, Action<string, string>? log = null)
    {
        _cache = cache;
        _log = log;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("HiddenDependencyManager/0.6 (Gradle/Maven dependency analyzer)");
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string group, string artifact, CancellationToken cancellationToken)
    {
        ValidateCoordinatePart(group, nameof(group));
        ValidateCoordinatePart(artifact, nameof(artifact));
        string groupPath = string.Join('/', group.Split('.').Select(Uri.EscapeDataString));
        string relativePath = $"{groupPath}/{Uri.EscapeDataString(artifact)}/maven-metadata.xml";
        string url = $"{BaseUrl}/{relativePath}";
        string xml = await GetTextAsync(url, MetadataCacheLifetime, cancellationToken);
        XDocument document = XDocument.Parse(xml);
        return document.Descendants().Where(element => element.Name.LocalName == "version")
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0 &&
                !System.Text.RegularExpressions.Regex.IsMatch(value, @"(?i)(?:-SNAPSHOT|-M\d+|-RC\d+|-BETA\d*|-ALPHA\d*)$"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<string> GetPomAsync(string group, string artifact, string version, CancellationToken cancellationToken)
    {
        ValidateCoordinatePart(group, nameof(group));
        ValidateCoordinatePart(artifact, nameof(artifact));
        ValidateCoordinatePart(version, nameof(version));
        string groupPath = string.Join('/', group.Split('.').Select(Uri.EscapeDataString));
        string escapedArtifact = Uri.EscapeDataString(artifact);
        string escapedVersion = Uri.EscapeDataString(version);
        string relativePath = $"{groupPath}/{escapedArtifact}/{escapedVersion}/{escapedArtifact}-{escapedVersion}.pom";
        return await GetTextAsync($"{BaseUrl}/{relativePath}", PomCacheLifetime, cancellationToken);
    }

    public async Task<byte[]> GetJarAsync(string group, string artifact, string version, CancellationToken cancellationToken)
    {
        ValidateCoordinatePart(group, nameof(group));
        ValidateCoordinatePart(artifact, nameof(artifact));
        ValidateCoordinatePart(version, nameof(version));

        string groupPath = string.Join('/', group.Split('.').Select(Uri.EscapeDataString));
        string escapedArtifact = Uri.EscapeDataString(artifact);
        string escapedVersion = Uri.EscapeDataString(version);
        string url = $"{BaseUrl}/{groupPath}/{escapedArtifact}/{escapedVersion}/{escapedArtifact}-{escapedVersion}.jar";
        string cacheKey = "binary:" + url;

        byte[]? cached = await _cache.GetBytesAsync(cacheKey, cancellationToken);
        if (cached is not null)
        {
            _log?.Invoke("CACHE", $"HIT JAR {group}:{artifact}:{version} ({cached.Length:N0} bytes)");
            return cached;
        }

        _log?.Invoke("HTTP", $"GET JAR {url}");
        using HttpResponseMessage response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException($"Maven Central does not contain a default JAR for {group}:{artifact}:{version}.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > 200L * 1024 * 1024)
            throw new InvalidDataException($"JAR is too large for automatic analysis ({contentLength:N0} bytes): {group}:{artifact}:{version}.");
        byte[] content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (content.Length == 0)
            throw new InvalidDataException($"Maven Central returned an empty JAR for {group}:{artifact}:{version}.");

        await _cache.SetBytesAsync(cacheKey, content, JarCacheLifetime, cancellationToken);
        _log?.Invoke("HTTP", $"Cached JAR {group}:{artifact}:{version} ({content.Length:N0} bytes).");
        return content;
    }

    private async Task<string> GetTextAsync(string url, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        string? cached = await _cache.GetAsync(url, cancellationToken);
        if (cached is not null)
        {
            _log?.Invoke("CACHE", $"HIT {url}");
            return cached;
        }

        _log?.Invoke("HTTP", $"GET {url}");
        using HttpResponseMessage response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException($"Maven Central does not contain: {url}");
        response.EnsureSuccessStatusCode();
        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        await _cache.SetAsync(url, content, lifetime, cancellationToken);
        _log?.Invoke("HTTP", $"Cached {response.StatusCode} response ({content.Length:N0} characters).");
        return content;
    }

    private static void ValidateCoordinatePart(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !System.Text.RegularExpressions.Regex.IsMatch(value, @"^[A-Za-z0-9_.+\-]+$"))
            throw new InvalidDataException($"Invalid Maven coordinate part '{value}' ({parameterName}).");
    }

    public void Dispose() => _httpClient.Dispose();
}
