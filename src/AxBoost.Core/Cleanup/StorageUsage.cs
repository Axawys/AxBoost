namespace AxBoost.Core.Cleanup;

public sealed record StorageUsage(long Total, long Free)
{
    public long Used => Math.Max(0, Total - Free);
    public double Percent => PercentOf(Used, Total);
    public string Summary => $"{CleanupSize.Format(Used)} занято · {CleanupSize.Format(Free)} свободно";

    public static double PercentOf(long bytes, long total) =>
        total > 0 ? Math.Clamp(100.0 * bytes / total, 0, 100) : 0;

    public static StorageUsage? ReadSystemDisk()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrEmpty(root)) return null;

        try
        {
            var disk = new DriveInfo(root);
            return new(disk.TotalSize, disk.TotalFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
