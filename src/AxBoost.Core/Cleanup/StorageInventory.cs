using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace AxBoost.Core.Cleanup;

public sealed record StorageEntry(string Name, long Bytes, string? Location = null);

public interface IStorageInventory
{
    long? ReadDownloads(CancellationToken ct);
    void ScanUserFolders(IProgress<StorageEntry> progress, CancellationToken ct);
    void ScanApps(IProgress<StorageEntry> progress, CancellationToken ct);
}

public sealed class StorageInventory : IStorageInventory
{
    private static readonly EnumerationOptions Enumeration = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline,
    };

    public long? ReadDownloads(CancellationToken ct)
    {
        try
        {
            var path = WindowsCleanupShell.GetDownloadsPath();
            return path is not null ? Measure(path, ct) : null;
        }
        catch (Exception ex) when (IsReadError(ex)) { return null; }
    }

    public void ScanUserFolders(IProgress<StorageEntry> progress, CancellationToken ct)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(profile)) return;
        var folders = Directory.GetDirectories(profile, "*", Enumeration)
            .Where(path => !Path.GetFileName(path).Equals("AppData", StringComparison.OrdinalIgnoreCase));
        Environment.SpecialFolder[] known =
        [
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos,
        ];
        foreach (var path in folders.Concat(known.Select(Environment.GetFolderPath)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (Measure(path, ct) is > 0 and var bytes)
                progress.Report(new(Path.GetFileName(path), bytes, path));
        }
    }

    public void ScanApps(IProgress<StorageEntry> progress, CancellationToken ct)
    {
        var apps = ReadDesktopApps(ct).ToArray();
        var scannedLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in apps.GroupBy(app => app.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var app = group.MaxBy(app => app.Bytes)!;
            var bytes = app.Bytes;
            if (app.Location is { } location)
            {
                var firstLocation = scannedLocations.Add(location);
                if (bytes <= 0 && firstLocation && IsProgramDirectory(location))
                    bytes = Measure(location, ct) ?? 0;
            }
            if (bytes > 0) progress.Report(app with { Bytes = bytes });
        }

        // Пакеты Store считаются по файлам установленного пакета. Фреймворки и ресурсы общих пакетов пропускаются.
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (package.IsFramework || package.IsResourcePackage || package.IsBundle || package.IsDevelopmentMode)
                        continue;
                    var location = package.InstalledLocation.Path;
                    if (!scannedLocations.Add(location)) continue;
                    if (Measure(location, ct) is > 0 and var bytes)
                        progress.Report(new(ReadPackageName(package), bytes, location));
                }
                catch (Exception ex) when (IsReadError(ex)) { }
            }
        }
        catch (Exception ex) when (IsReadError(ex)) { }
    }

    private static IEnumerable<StorageEntry> ReadDesktopApps(CancellationToken ct)
    {
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Default),
        })
        {
            using var registry = RegistryKey.OpenBaseKey(hive, view);
            using var key = registry.OpenSubKey(uninstall);
            if (key is null) continue;
            foreach (var keyName in key.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                StorageEntry? app = null;
                try
                {
                    using var entry = key.OpenSubKey(keyName);
                    if (entry?.GetValue("DisplayName") is string name && !string.IsNullOrWhiteSpace(name)
                        && entry.GetValue("SystemComponent") is not 1 && entry.GetValue("ParentKeyName") is null
                        && entry.GetValue("ReleaseType") is not ("Update" or "Security Update" or "Hotfix"))
                    {
                        var bytes = entry.GetValue("EstimatedSize") switch
                        {
                            int value when value > 0 => (long)value * 1024,
                            long value when value is > 0 and <= long.MaxValue / 1024 => value * 1024,
                            _ => 0,
                        };
                        var location = (entry.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        app = new(name.Trim(), bytes, string.IsNullOrEmpty(location) ? null : Path.TrimEndingDirectorySeparator(location));
                    }
                }
                catch (Exception ex) when (IsReadError(ex)) { }
                if (app is not null) yield return app;
            }
        }
    }

    private static bool IsProgramDirectory(string location)
    {
        if (!Path.IsPathFullyQualified(location) || location.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        var parent = Path.GetDirectoryName(path);
        if (parent is null) return false;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(local, "Programs"),
        }.Any(root => !string.IsNullOrEmpty(root) && string.Equals(parent, root, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadPackageName(Package package)
    {
        try { return string.IsNullOrWhiteSpace(package.DisplayName) ? package.Id.Name : package.DisplayName; }
        catch (Exception ex) when (IsReadError(ex)) { return package.Id.Name; }
    }

    private static long? Measure(string path, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(path))
            return null;
        try { CleanupFiles.EnsurePlainDirectory(path); }
        catch (Exception ex) when (IsReadError(ex)) { return null; }

        var pending = new Stack<string>();
        pending.Push(path);
        long bytes = 0;
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Enumeration))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((entry.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0) continue;
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else if (entry is FileInfo file) bytes += file.Length;
                }
            }
            catch (Exception ex) when (IsReadError(ex)) { }
        }
        return bytes;
    }

    private static bool IsReadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException
            or ArgumentException or NotSupportedException or InvalidOperationException;
}
