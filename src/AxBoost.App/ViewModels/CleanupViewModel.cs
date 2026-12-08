using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AxBoost.App.Services;
using AxBoost.Core.Cleanup;
using Microsoft.Extensions.Logging;

namespace AxBoost.App.ViewModels;

public sealed record StorageBar(string Title, long Bytes, long Total, string? Location = null)
{
    public string Size => CleanupSize.Format(Bytes);
    public double Percent => StorageUsage.PercentOf(Bytes, Total);
    public string Band => UsageBand(Percent);

    public static string UsageBand(double percent) => percent >= 85 ? "High" : percent >= 65 ? "Medium" : "Low";
}

public sealed partial class CleanupCategoryViewModel(string title, string hint, params string[] ruleIds) : ObservableObject
{
    public string Title { get; } = title;
    public string Hint { get; } = hint;
    public IReadOnlyList<string> RuleIds { get; } = ruleIds;
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool HasItems { get; set; }
    [ObservableProperty] public partial StorageBar? Usage { get; set; }
}

public sealed partial class CleanupViewModel : ObservableObject, INavigationAware
{
    private const string DownloadsId = "downloads";
    private const string RecycleBinId = "recycle-bin";
    private readonly DiskCleanupService _cleanup;
    private readonly IStorageInventory _inventory;
    private readonly AppState _state;
    private readonly DialogService _dialogs;
    private readonly ILogger<CleanupViewModel> _log;
    private CleanupScan? _scan;

    public CleanupViewModel(DiskCleanupService cleanup, IStorageInventory inventory, AppState state, DialogService dialogs,
        ILogger<CleanupViewModel> log)
    {
        (_cleanup, _inventory, _state, _dialogs, _log) = (cleanup, inventory, state, dialogs, log);
        foreach (var category in Categories)
            category.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(CleanupCategoryViewModel.IsSelected)) UpdateSelection();
            };
    }

    public IReadOnlyList<CleanupCategoryViewModel> Categories { get; } =
    [
        new("Загрузки", "Личные файлы. Удаляются безвозвратно.", DownloadsId),
        new("Кэш приложений", "Кэши Chrome, Edge, Brave и Firefox. Очищаются файлы старше суток.", "app-caches"),
        new("Кэш системы", "Эскизы Проводника и шейдеры DirectX. Очищаются файлы старше суток.", "thumbnails", "shaders"),
        new("Временные файлы", "Временные файлы пользователя и Windows старше 7 дней.", "user-temp", "windows-temp"),
        new("Отчёты и дампы", "Диагностика Windows и приложений старше 7 дней.", "error-reports", "crash-dumps"),
        new("Ярлыки и пустые папки", "Неработающие ярлыки и безопасные для удаления пустые папки.", "shortcuts"),
        new("Корзина", "Корзина текущего пользователя на всех дисках.", RecycleBinId),
    ];

    [ObservableProperty] public partial StorageBar? Disk { get; set; }
    [ObservableProperty] public partial string DiskSummary { get; set; } = "—";
    [ObservableProperty] public partial IReadOnlyList<StorageBar> UserFolders { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<StorageBar> InstalledApps { get; set; } = [];
    [ObservableProperty] public partial string? FoldersStatus { get; set; }
    [ObservableProperty] public partial string? AppsStatus { get; set; }
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty] public partial bool IsScanning { get; set; }
    [ObservableProperty] public partial bool IsScanReady { get; set; }
    [ObservableProperty] public partial bool CanClean { get; set; }
    [ObservableProperty] public partial string CleanButtonText { get; set; } = "Очистить";

    public Task OnNavigatedToAsync() => AnalyzeCommand.IsRunning || CleanCommand.IsRunning
        ? Task.CompletedTask
        : AnalyzeCommand.ExecuteAsync(null);

    [RelayCommand]
    private async Task AnalyzeAsync(CancellationToken ct)
    {
        IsScanning = true;
        IsScanReady = false;
        _scan = null;
        Status = "Сканирование…";
        Disk = null;
        DiskSummary = "—";
        UserFolders = [];
        InstalledApps = [];
        FoldersStatus = null;
        AppsStatus = null;
        foreach (var category in Categories)
        {
            category.IsSelected = false;
            category.Usage = null;
            category.HasItems = false;
        }
        UpdateSelection();

        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        _cleanableBytes.Clear();
        var acceptProgress = true;
        try
        {
            var disk = await Task.Run(StorageUsage.ReadSystemDisk, ct);
            if (disk is not null)
            {
                Disk = new("Системный диск", disk.Used, disk.Total);
                DiskSummary = disk.Summary;
            }
            else DiskSummary = "Недоступно";

            var progress = new Progress<CleanupCategoryProgress>(step =>
            {
                if (!acceptProgress || ct.IsCancellationRequested) return;
                totals[step.CategoryId] = totals.GetValueOrDefault(step.CategoryId) + step.Bytes;
                UpdateCategoryBars(totals);
            });

            var scan = await _cleanup.AnalyzeAsync(ct: ct, categoryProgress: progress);
            var results = await Task.Run(() => scan.Items.GroupBy(item => item.CategoryId).ToDictionary(
                group => group.Key, group => (Bytes: group.Sum(item => item.Bytes), Count: (long)group.Count())), ct);
            acceptProgress = false;
            results[RecycleBinId] = (scan.RecycleBin?.Bytes ?? 0, scan.RecycleBin?.Items ?? 0);
            foreach (var (id, result) in results)
                _cleanableBytes.Add(id, result.Bytes);
            foreach (var category in Categories)
            {
                category.HasItems = category.RuleIds.Sum(id => results.GetValueOrDefault(id).Count) > 0;
            }
            totals.Clear();
            foreach (var id in Categories.SelectMany(category => category.RuleIds))
                if (id != DownloadsId || scan.MeasuredBytes.ContainsKey(id) || results.ContainsKey(id))
                    totals[id] = scan.MeasuredBytes.GetValueOrDefault(id, results.GetValueOrDefault(id).Bytes);
            UpdateCategoryBars(totals);

            if (!scan.MeasuredBytes.ContainsKey(DownloadsId))
            {
                var downloads = await Task.Run(() => _inventory.ReadDownloads(ct), ct);
                if (downloads is { } bytes)
                {
                    totals[DownloadsId] = bytes;
                    UpdateCategoryBars(totals);
                }
            }

            _scan = scan;
            FoldersStatus = "Сканирование папок…";
            await ScanRankingAsync(_inventory.ScanUserFolders, 5, list => UserFolders = list, ct);
            FoldersStatus = UserFolders.Count == 0 ? "Размер папок недоступен" : null;

            AppsStatus = "Сканирование приложений…";
            await ScanRankingAsync(_inventory.ScanApps, 10, list => InstalledApps = list, ct);
            AppsStatus = InstalledApps.Count == 0 ? "Размер приложений недоступен" : null;
            Status = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _scan = null;
            Status = "Сканирование остановлено";
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка анализа диска");
            Status = _scan is null ? "Не удалось завершить сканирование" : "Часть размеров недоступна";
        }
        finally
        {
            acceptProgress = false;
            IsScanning = false;
            IsScanReady = _scan is not null;
            FoldersStatus = UserFolders.Count == 0 ? "Размер папок недоступен" : null;
            AppsStatus = InstalledApps.Count == 0 ? "Размер приложений недоступен" : null;
            UpdateSelection();
        }
    }

    private void UpdateCategoryBars(IReadOnlyDictionary<string, long> bytesByCategory)
    {
        var total = bytesByCategory.Values.Sum();
        foreach (var category in Categories)
            if (category.RuleIds.Any(bytesByCategory.ContainsKey))
                category.Usage = new(category.Title, category.RuleIds.Sum(id => bytesByCategory.GetValueOrDefault(id)), total);
    }

    private static async Task ScanRankingAsync(Action<IProgress<StorageEntry>, CancellationToken> scan, int limit,
        Action<IReadOnlyList<StorageBar>> publish, CancellationToken ct)
    {
        var entries = new List<StorageEntry>(limit);
        var progress = new Progress<StorageEntry>(entry =>
        {
            if (ct.IsCancellationRequested) return;
            if (entries.Count == limit && entry.Bytes <= entries[^1].Bytes) return;
            entries.Add(entry);
            entries.Sort((left, right) => right.Bytes.CompareTo(left.Bytes));
            if (entries.Count > limit) entries.RemoveAt(limit);
            var largest = entries[0].Bytes;
            publish(entries.Select(item => new StorageBar(item.Name, item.Bytes, largest, item.Location)).ToArray());
        });
        await Task.Run(() => scan(progress, ct), ct);
    }

    private void UpdateSelection()
    {
        var scan = _scan;
        var selected = SelectedIds();
        var count = selected.Count;
        var bytes = scan is null || count == 0 ? 0 :
            Categories.Where(category => category.IsSelected).Sum(category => ScannedBytes(category));
        const double megabyte = 1024 * 1024;
        var size = bytes >= 1024 * megabyte ? $"{bytes / (1024 * megabyte):0.#} ГБ"
            : bytes > 0 && bytes < megabyte ? "< 1 МБ" : $"{bytes / megabyte:0} МБ";
        CleanButtonText = $"Очистить · {size}";
        CanClean = IsScanReady && count > 0;
    }

    private readonly Dictionary<string, long> _cleanableBytes = new(StringComparer.Ordinal);

    private long ScannedBytes(CleanupCategoryViewModel category) =>
        category.RuleIds.Sum(id => _cleanableBytes.GetValueOrDefault(id));

    private HashSet<string> SelectedIds() => Categories.Where(category => category.IsSelected && category.HasItems)
        .SelectMany(category => category.RuleIds).ToHashSet(StringComparer.Ordinal);

    [RelayCommand]
    private async Task CleanAsync(CancellationToken ct)
    {
        if (!CanClean || _scan is not { } scan) return;
        var selected = SelectedIds();
        var names = string.Join(", ", Categories.Where(category => category.IsSelected && category.HasItems)
            .Select(category => category.Title));
        if (!await _dialogs.ConfirmAsync("Удалить выбранное?", $"{names}.\n\nФайлы будут удалены безвозвратно.", "Удалить"))
            return;

        string? cleanupStatus = null;
        try
        {
            var directories = await Task.Run(() => scan.Items.Where(item => item.IsDirectory && selected.Contains(item.CategoryId))
                .Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase), ct);
            CleanupResult result;
            using (_state.BeginBusy("Очистка…", CleanCommand.Cancel))
                result = await _cleanup.CleanAsync(scan, selected, new Progress<string>(text => _state.BusyText = text), ct,
                    selectedDirectories: directories);
            var title = result.Cancelled ? "Очистка остановлена" : "Очистка завершена";
            cleanupStatus = $"{title} · {CleanupSize.Format(result.DeletedBytes + result.RecycleBinBytes)} удалено";
            if (result.SkippedFiles + result.SkippedDirectories > 0)
                cleanupStatus += $" · пропущено {result.SkippedFiles + result.SkippedDirectories}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cleanupStatus = "Очистка остановлена";
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка очистки диска");
            await _dialogs.ShowInfoAsync("Очистка не завершена", ex.Message);
        }
        await AnalyzeCommand.ExecuteAsync(null);
        Status ??= cleanupStatus;
    }
}
