namespace HiddenDependencyManager.Storage;

internal static class StoragePaths
{
    public static string DataDirectory => Path.Combine(AppContext.BaseDirectory, "Data");
    public static string DatabasePath => Path.Combine(DataDirectory, "HiddenDependencyManager.db");
    public static string TrivyExecutableSettingPath => Path.Combine(DataDirectory, "trivy-executable.txt");
    public static string CveReportsDirectory => Path.Combine(DataDirectory, "CVEReports");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CveReportsDirectory);
        string probe = Path.Combine(DataDirectory, $"write-test-{Guid.NewGuid():N}.tmp");
        using (File.Create(probe)) { }
        File.Delete(probe);
    }
}
