namespace AxBoost.Core;

public static class AppPaths
{
    public static string DataDirectory { get; } =
        ResolveDataDirectory(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

    public static string BackupFile => Path.Combine(DataDirectory, "backup.json");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    internal static string ResolveDataDirectory(string commonData)
    {
        var current = Path.Combine(commonData, "AxBoost");
        var legacy = Path.Combine(commonData, "Corelight");
        return !Path.Exists(current) && Path.Exists(legacy) ? legacy : current;
    }
}
