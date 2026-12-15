using System.Net.Http;
using System.Text.Json;

namespace HiddenDependencyManager.Services;

internal sealed record JavaVersionOption(int Version, bool IsLts)
{
    public string Display => $"Java {Version}" + (IsLts ? " (LTS)" : "");
    public override string ToString() => Display;
}

/// <summary>Loads GA Java feature releases produced by Eclipse Temurin (Adoptium).</summary>
internal sealed class JavaReleaseCatalog : IDisposable
{
    private const string AvailableReleasesUrl = "https://api.adoptium.net/v3/info/available_releases";
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    public bool LastLoadUsedFallback { get; private set; }

    public async Task<IReadOnlyList<JavaVersionOption>> GetAvailableVersionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(AvailableReleasesUrl, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            JsonElement root = document.RootElement;

            HashSet<int> releases = ReadIntegerArray(root, "available_releases");
            HashSet<int> lts = ReadIntegerArray(root, "available_lts_releases");
            releases.UnionWith(lts);
            releases.RemoveWhere(version => version < 8 || version > 99);

            if (releases.Count == 0)
                throw new InvalidDataException("Adoptium returned an empty Java release list.");

            LastLoadUsedFallback = false;
            return releases.OrderBy(version => version)
                .Select(version => new JavaVersionOption(version, lts.Contains(version)))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keep the controls usable when the Adoptium API is temporarily unavailable.
            LastLoadUsedFallback = true;
            int[] fallback = [8, 11, 17, 21, 25, 26];
            HashSet<int> lts = [8, 11, 17, 21, 25];
            return fallback.Select(version => new JavaVersionOption(version, lts.Contains(version))).ToList();
        }
    }

    private static HashSet<int> ReadIntegerArray(JsonElement root, string propertyName)
    {
        var result = new HashSet<int>();
        if (!root.TryGetProperty(propertyName, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            return result;

        foreach (JsonElement item in array.EnumerateArray())
            if (item.TryGetInt32(out int value))
                result.Add(value);
        return result;
    }

    public void Dispose() => _httpClient.Dispose();
}
