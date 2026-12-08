using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AxBoost.App.Services;
using AxBoost.Core.Actions;
using AxBoost.Core.Backup;
using AxBoost.Core.Scanning;
using AxBoost.Core.Startup;
using AxBoost.Core.Tweaks;
using Microsoft.Extensions.Logging;

namespace AxBoost.App.ViewModels;

public sealed record BoostGroup(CategoryInfo Category, ObservableCollection<BoostItemViewModel> Items)
{
    public string Title => Category.Title;
}

public sealed partial class BoostItemViewModel(TweakStatus status, Func<BoostItemViewModel, Task> apply) : ObservableObject
{
    public TweakDefinition Tweak => status.Tweak;
    public string Title => Tweak.Title;
    public TweakRisk Risk => Tweak.Risk;
    public string? Help => Tweak.Category == TweakCategory.Apps ? Tweak.Warning ?? Tweak.AvailabilityNote : Tweak.Description;
    public string ActionText => Tweak.Category switch
    {
        TweakCategory.Apps => "Удалить",
        TweakCategory.Services => "Отключить",
        _ => "Применить",
    };

    [ObservableProperty] public partial bool IsSelected { get; set; }
    public bool IsRecommended => status.IsPreselected;
    internal bool IsSuggestion => status.IsSuggestion;

    [RelayCommand] private Task ApplyAsync() => apply(this);
}

public sealed partial class StartupItemViewModel(StartupItem item, Func<StartupItemViewModel, Task> disable) : ObservableObject
{
    public StartupItem Item { get; } = item;
    public string Title => Item.DisplayName;

    [RelayCommand] private Task DisableAsync() => disable(this);
}

public sealed partial class BoostViewModel(
    StartupManager startup,
    IBackupStore backups,
    ApplyCoordinator coordinator,
    AppState state,
    NavigationService navigation,
    DialogService dialogs,
    ILogger<BoostViewModel> log) : ObservableObject, INavigationAware
{
    private CancellationTokenSource? _scanCancellation;
    private Task? _scanTask;
    private bool _isActive;

    public ObservableCollection<BoostItemViewModel> Apps { get; } = [];
    public ObservableCollection<BoostGroup> Groups { get; } = [];
    public ObservableCollection<StartupItemViewModel> StartupItems { get; } = [];
    [ObservableProperty] public partial bool IsScanning { get; set; }
    [ObservableProperty] public partial double ScanPercent { get; set; }
    [ObservableProperty] public partial string? ScanWarning { get; set; }
    [ObservableProperty] public partial string? StartupWarning { get; set; }
    [ObservableProperty] public partial bool HasNoApps { get; set; }
    [ObservableProperty] public partial bool HasNoOptions { get; set; }
    [ObservableProperty] public partial bool HasNoStartup { get; set; }
    [ObservableProperty] public partial int SelectedCount { get; set; }
    [ObservableProperty] public partial bool HasRecommendations { get; set; }
    [ObservableProperty] public partial bool ExpandAppsByDefault { get; set; } = true;
    [ObservableProperty] public partial bool ExpandOptionsByDefault { get; set; }
    [ObservableProperty] public partial bool ExpandStartupByDefault { get; set; }

    private IEnumerable<BoostItemViewModel> AllItems => Apps.Concat(Groups.SelectMany(group => group.Items));

    public async Task OnNavigatedToAsync()
    {
        _isActive = true;
        if (_scanCancellation?.IsCancellationRequested == true && _scanTask is { } stopping)
            await stopping;
        if (_isActive && !state.IsBusy) await StartScanAsync();
    }

    public void OnNavigatedFrom()
    {
        _isActive = false;
        _scanCancellation?.Cancel();
    }

    private Task StartScanAsync() => _scanTask is { IsCompleted: false } active
        ? active
        : _scanTask = ScanAsync();

    private async Task StopScanAsync()
    {
        if (_scanCancellation is not { } cancellation || _scanTask is not { IsCompleted: false } scan)
            return;
        cancellation.Cancel();
        await scan;
    }

    private async Task ScanAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _scanCancellation = cancellation;
        IsScanning = true;
        ScanPercent = 0;
        var selected = GetSelectedIds();
        ClearOptions();
        StartupItems.Clear();
        HasNoStartup = false;
        ScanWarning = StartupWarning = null;
        try
        {
            await Task.WhenAll(ScanOptionsAsync(selected, cancellation.Token), ScanStartupAsync(cancellation.Token));
            if (!cancellation.IsCancellationRequested)
            {
                UpdateExpansionDefaults();
                ScanPercent = 100;
            }
        }
        finally
        {
            _scanCancellation = null;
            IsScanning = false;
        }
    }

    private async Task ScanStartupAsync(CancellationToken ct)
    {
        try
        {
            var scan = await Task.Run(startup.GetItems, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var item in scan.Items.Where(item => item.IsEnabled))
                StartupItems.Add(new StartupItemViewModel(item, DisableStartupAsync));
            HasNoStartup = StartupItems.Count == 0;
            StartupWarning = scan.Problems.Count > 0 ? "Часть автозагрузки недоступна" : null;
            foreach (var problem in scan.Problems)
                log.LogWarning("Не удалось прочитать запись автозагрузки: {Problem}", problem);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StartupWarning = "Не удалось проверить автозагрузку";
            log.LogError(ex, "Ошибка проверки автозагрузки");
        }
    }

    private async Task ScanOptionsAsync(HashSet<string> selected, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        try
        {
            var report = await state.RefreshTweakStatusesAsync(ReportStepAsync, ct);
            ct.ThrowIfCancellationRequested();
            UpdateEmptyStates(report);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ScanWarning = "Не удалось проверить настройки";
            log.LogError(ex, "Ошибка проверки настроек");
        }

        Task ReportStepAsync(ScanStep step)
        {
            if (dispatcher is not null)
                return dispatcher.InvokeAsync(() => ShowStep(step), DispatcherPriority.Background, ct).Task;
            ShowStep(step);
            return Task.CompletedTask;
        }

        void ShowStep(ScanStep step)
        {
            if (ct.IsCancellationRequested) return;
            AddOption(step.Status, selected);
            ScanPercent = step.Fraction * 95;
        }
    }

    internal void ShowReport(ScanReport report)
    {
        var selected = GetSelectedIds();
        ClearOptions();
        foreach (var status in report.Statuses) AddOption(status, selected);
        UpdateEmptyStates(report);
        UpdateExpansionDefaults();
    }

    private HashSet<string> GetSelectedIds() => AllItems.Where(item => item.IsSelected)
        .Select(item => item.Tweak.Id).ToHashSet(StringComparer.Ordinal);

    private void AddOption(TweakStatus status, HashSet<string> selected)
    {
        if (!status.CanApply) return;
        var item = new BoostItemViewModel(status, ApplySingleAsync);
        var rows = Apps;
        if (item.Tweak.Category != TweakCategory.Apps)
        {
            var group = Groups.FirstOrDefault(group => group.Category.Category == item.Tweak.Category);
            if (group is null)
            {
                var category = CategoryInfo.All.First(info => info.Category == item.Tweak.Category);
                var index = CategoryInfo.All.TakeWhile(info => info != category)
                    .Count(info => Groups.Any(existing => existing.Category == info));
                group = new BoostGroup(category, []);
                Groups.Insert(index, group);
            }
            rows = group.Items;
        }

        var position = rows.TakeWhile(existing => existing.IsSuggestion == item.IsSuggestion
            ? existing.Tweak.Impact >= item.Tweak.Impact
            : existing.IsSuggestion).Count();
        rows.Insert(position, item);
        item.PropertyChanged += OnItemChanged;
        item.IsSelected = selected.Contains(item.Tweak.Id);
        if (item.IsRecommended) HasRecommendations = true;
    }

    private void ClearOptions()
    {
        foreach (var item in AllItems) item.PropertyChanged -= OnItemChanged;
        Apps.Clear();
        Groups.Clear();
        HasNoApps = HasNoOptions = HasRecommendations = false;
        UpdateSelection();
    }

    private void UpdateEmptyStates(ScanReport report)
    {
        HasNoApps = Apps.Count == 0;
        HasNoOptions = Groups.Count == 0;
        ScanWarning = report.UnknownItems.Count > 0 ? $"Не удалось проверить: {report.UnknownItems.Count}" : null;
    }

    private void UpdateExpansionDefaults()
    {
        const int shortListLimit = 5;
        ExpandAppsByDefault = Apps.Count is > 0 and <= shortListLimit;
        ExpandOptionsByDefault = Groups.Sum(group => group.Items.Count) is > 0 and <= shortListLimit;
        ExpandStartupByDefault = StartupItems.Count is > 0 and <= shortListLimit;
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(BoostItemViewModel.IsSelected)) return;
        if (sender is BoostItemViewModel { IsSelected: true, Tweak.ExclusiveGroup: { } group } selected)
        {
            foreach (var item in AllItems.Where(item => item != selected && item.Tweak.ExclusiveGroup == group))
                item.IsSelected = false;
        }
        UpdateSelection();
    }

    private void UpdateSelection() => SelectedCount = AllItems.Count(item => item.IsSelected);

    [RelayCommand]
    private void SelectRecommended()
    {
        foreach (var item in AllItems.Where(item => item.IsRecommended))
            item.IsSelected = true;
    }

    [RelayCommand]
    private async Task ApplySelectedAsync()
    {
        var selected = AllItems.Where(item => item.IsSelected).Select(item => item.Tweak).ToArray();
        if (selected.Length == 0) return;
        var list = string.Join("\n", selected.Select(tweak =>
            "• " + tweak.Title + (string.IsNullOrWhiteSpace(tweak.Warning) ? "" : $" — {tweak.Warning}")));
        if (selected.Any(tweak => tweak.Category == TweakCategory.Apps))
            list += "\n\nПриложения Microsoft Store удаляются у всех пользователей ПК.";
        if (!await dialogs.ConfirmAsync("Применить изменения?", list, "Применить")) return;
        await ApplyAsync(selected, showSummary: true);
    }

    private async Task ApplySingleAsync(BoostItemViewModel item)
    {
        var tweak = item.Tweak;
        var isApp = tweak.Category == TweakCategory.Apps;
        if (isApp || tweak.Risk != TweakRisk.Safe || !string.IsNullOrWhiteSpace(tweak.Warning))
        {
            var message = isApp ? tweak.Title : tweak.Description;
            if (tweak.Actions.OfType<AppxPackageAction>().Any())
                message += "\n\nПриложение удалится у всех пользователей ПК.";
            if (!string.IsNullOrWhiteSpace(tweak.Warning)) message += "\n\n" + tweak.Warning;
            if (!string.IsNullOrWhiteSpace(tweak.AvailabilityNote)) message += "\n\n" + tweak.AvailabilityNote;
            if (!await dialogs.ConfirmAsync(isApp ? "Удалить приложение?" : tweak.Title, message, item.ActionText)) return;
        }
        await ApplyAsync([tweak], showSummary: false);
    }

    private async Task ApplyAsync(IReadOnlyList<TweakDefinition> tweaks, bool showSummary)
    {
        var version = state.ChangeVersion;
        try
        {
            using (state.BeginBusy("Применение настроек…"))
            {
                await StopScanAsync();
                await coordinator.ApplyAsync(tweaks, showSummary: showSummary);
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Не удалось применить настройки");
            await dialogs.ShowInfoAsync("Ошибка", ex.Message);
        }
        if (_isActive && (ScanPercent < 100 || state.ChangeVersion != version))
            await StartScanAsync();
    }

    private async Task DisableStartupAsync(StartupItemViewModel item)
    {
        try
        {
            using (state.BeginBusy("Отключение автозагрузки…"))
            {
                await StopScanAsync();
                using var identity = WindowsIdentity.GetCurrent();
                var sid = identity.User?.Value ?? throw new InvalidOperationException("Не удалось определить учётную запись Windows.");
                await Task.Run(() => startup.Disable(item.Item, sid, backups));
                StartupItems.Remove(item);
                HasNoStartup = StartupItems.Count == 0;
                UpdateExpansionDefaults();
                state.MarkSystemChanged();
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Не удалось отключить автозагрузку {Item}", item.Title);
            await dialogs.ShowInfoAsync("Автозагрузка не изменена", ex.Message);
        }
        if (_isActive && ScanPercent < 100) await StartScanAsync();
    }

    [RelayCommand] private void OpenHistory() => navigation.NavigateTo<HistoryViewModel>();
}
