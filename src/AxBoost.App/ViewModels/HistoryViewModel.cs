using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Principal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AxBoost.App.Services;
using AxBoost.Core.Actions;
using AxBoost.Core.Backup;
using AxBoost.Core.Catalog;
using AxBoost.Core.Startup;
using AxBoost.Core.Tweaks;
using Microsoft.Extensions.Logging;

namespace AxBoost.App.ViewModels;

public sealed record HistoryItemViewModel(BackupRecord Record, TweakDefinition? Tweak)
{
    public string Title => Record.Title;
    public bool CanRevert => Record.Startup is not null || Tweak is not null;
    public bool CanRevertAutomatically => Record.Startup is not null || Tweak is { RequiresManualRestore: false };
}

public sealed partial class HistoryViewModel(
    TweakCatalog catalog,
    TweakEngine engine,
    StartupManager startup,
    ApplyCoordinator coordinator,
    DialogService dialogs,
    NavigationService navigation,
    AppState state,
    ILogger<HistoryViewModel> log) : ObservableObject, INavigationAware
{
    public ObservableCollection<HistoryItemViewModel> Items { get; } = [];

    [ObservableProperty] public partial bool HasNoItems { get; set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RevertAllCommand))]
    public partial bool HasAutomaticChanges { get; set; }

    public Task OnNavigatedToAsync()
    {
        Reload();
        return Task.CompletedTask;
    }

    [RelayCommand] private void GoBack() => navigation.NavigateTo<BoostViewModel>();

    [RelayCommand]
    private async Task RevertAsync(HistoryItemViewModel item)
    {
        try
        {
            if (item.Record.Startup is not null)
            {
                using (state.BeginBusy("Восстановление автозагрузки…"))
                {
                    await RestoreStartupAsync(item.Record);
                }
            }
            else if (item.Tweak is { RequiresManualRestore: true } manual)
                await RestoreManuallyAsync(manual);
            else if (item.Tweak is { } tweak)
            {
                var reverted = await coordinator.RevertAsync([tweak], showSummary: false);
                if (!reverted && GetStorePage(tweak) is { } target &&
                    await dialogs.ConfirmAsync(tweak.Title, "Попробуйте установить приложение через Microsoft Store.", "Открыть Store"))
                    OpenPage(target);
            }

            Reload();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Не удалось откатить {Change}", item.Record.TweakId);
            await dialogs.ShowInfoAsync("Откат не завершён", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasAutomaticChanges))]
    private async Task RevertAllAsync()
    {
        var items = Items.ToArray();
        var automatic = items.Where(item => item.CanRevertAutomatically).ToArray();
        if (automatic.Length == 0) return;

        var message = $"Изменений для автоматического отката: {automatic.Length}.";
        var remaining = items.Where(item => !item.CanRevertAutomatically).Select(item => $"• {item.Title}").ToArray();
        if (remaining.Length > 0)
            message += "\n\nПотребуют отдельного действия:\n" + string.Join("\n", remaining);
        if (!await dialogs.ConfirmAsync("Откатить все изменения?", message, "Откатить")) return;

        var startupFailures = new List<string>();
        try
        {
            using (state.BeginBusy("Откат изменений…"))
            {
                var tweaks = automatic.Where(item => item.Record.Startup is null).Select(item => item.Tweak!).ToArray();
                await coordinator.RevertAsync(tweaks, showSummary: false);
                foreach (var item in automatic.Where(item => item.Record.Startup is not null))
                {
                    state.BusyText = $"Восстановление: {item.Title}…";
                    try { await RestoreStartupAsync(item.Record); }
                    catch (Exception ex)
                    {
                        log.LogError(ex, "Не удалось восстановить {Change}", item.Record.TweakId);
                        startupFailures.Add($"{item.Title} — {ex.Message}");
                    }
                }
            }
        }
        finally { Reload(); }

        var pendingIds = Items.Select(item => item.Record.TweakId).ToHashSet(StringComparer.Ordinal);
        var restored = automatic.Count(item => !pendingIds.Contains(item.Record.TweakId));
        var summary = $"Откат выполнен: {restored} из {automatic.Length}.";
        if (Items.Count > 0) summary += $" В списке осталось: {Items.Count}.";
        if (startupFailures.Count > 0) summary += "\n\n" + string.Join("\n", startupFailures);
        await dialogs.ShowInfoAsync("Откат изменений", summary);
    }

    private async Task RestoreStartupAsync(BackupRecord record)
    {
        var sid = GetCurrentUserSid() ?? throw new InvalidOperationException("Не удалось определить учётную запись Windows.");
        await Task.Run(() => startup.Restore(record, sid, engine.Backups));
        state.MarkSystemChanged();
    }

    private async Task RestoreManuallyAsync(TweakDefinition tweak)
    {
        var target = tweak.RestoreHelpUrl ?? GetStorePage(tweak);
        var choice = await dialogs.ShowAsync(tweak.Title,
            tweak.RestoreHelpText ?? "Установите приложение вручную, затем проверьте возврат.",
            "Проверить возврат", target is null ? null : "Открыть страницу");
        if (choice == DialogChoice.Secondary && target is not null)
        {
            OpenPage(target);
            return;
        }
        if (choice != DialogChoice.Primary) return;

        bool restored;
        using (state.BeginBusy("Проверка возврата приложения…"))
            restored = await Task.Run(() => engine.TryConfirmManualAppRestoreAsync(tweak));
        if (restored)
            state.MarkSystemChanged();
        else
            await dialogs.ShowInfoAsync("Возврат не подтверждён",
                "Установите приложение для текущей учётной записи. Если оно было подготовлено для новых профилей, восстановите предустановку.");
    }

    private static string? GetStorePage(TweakDefinition tweak)
    {
        var storeId = tweak.Actions.OfType<AppxPackageAction>().Select(action => action.StoreId)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        return storeId is null ? null : $"ms-windows-store://pdp/?ProductId={Uri.EscapeDataString(storeId)}";
    }

    private static void OpenPage(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private void Reload()
    {
        var sid = GetCurrentUserSid();
        Items.Clear();
        foreach (var record in engine.Backups.GetAll().Where(record => record.Startup is null || record.Startup.UserSid == sid))
            Items.Add(new HistoryItemViewModel(record, catalog.Find(record.TweakId)));
        HasNoItems = Items.Count == 0;
        HasAutomaticChanges = Items.Any(item => item.CanRevertAutomatically);
    }

    private static string? GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }
}
