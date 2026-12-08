using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Controls;
using AxBoost.App.Services;
using AxBoost.Core.Platform;

namespace AxBoost.App.ViewModels;

public sealed record NavItem(string Title, SymbolRegular Icon, object Page);

public sealed partial class MainViewModel : ObservableObject
{
    private readonly DialogService _dialogs;
    private readonly IProcessRunner _runner;
    private readonly ILogger<MainViewModel> _log;

    public MainViewModel(
        AppState state,
        NavigationService navigation,
        DialogService dialogs,
        IProcessRunner runner,
        ILogger<MainViewModel> log,
        HomeViewModel home,
        BoostViewModel boost,
        HistoryViewModel history,
        CleanupViewModel cleanup)
    {
        State = state;
        _dialogs = dialogs;
        _runner = runner;
        _log = log;
        Items =
        [
            new NavItem("Главная", SymbolRegular.Home24, home),
            new NavItem("Очистка", SymbolRegular.Delete24, cleanup),
            new NavItem("Ускорение", SymbolRegular.Flash24, boost),
        ];
        navigation.NavigationRequested += type =>
        {
            if (type == typeof(HistoryViewModel))
            {
                SelectedItem = null;
                CurrentPage = history;
                _ = NavigateAsync(history);
            }
            else if (Items.FirstOrDefault(item => item.Page.GetType() == type) is { } item)
                SelectedItem = item;
        };
    }

    public AppState State { get; }

    public IReadOnlyList<NavItem> Items { get; }

    [ObservableProperty]
    public partial NavItem? SelectedItem { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChangePage))]
    public partial object? CurrentPage { get; set; }

    public bool IsChangePage => CurrentPage is BoostViewModel or HistoryViewModel;

    partial void OnCurrentPageChanged(object? oldValue, object? newValue)
    {
        if (oldValue is INavigationAware page) page.OnNavigatedFrom();
    }

    partial void OnSelectedItemChanged(NavItem? value)
    {
        CurrentPage = value?.Page;
        if (value?.Page is INavigationAware page)
            _ = NavigateAsync(page);
    }

    private async Task NavigateAsync(INavigationAware page)
    {
        try
        {
            await page.OnNavigatedToAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ошибка при открытии страницы");
            await _dialogs.ShowInfoAsync("Ошибка", ex.Message);
        }
    }

    [RelayCommand]
    private async Task RebootAsync()
    {
        var confirmed = await _dialogs.ConfirmAsync(
            "Перезагрузить компьютер?",
            "Сохраните открытые документы. Компьютер перезагрузится сразу после подтверждения.",
            "Перезагрузить");
        if (!confirmed)
            return;

        var result = await _runner.RunAsync(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), ["/r", "/t", "0"], TimeSpan.FromSeconds(30));
        if (!result.Succeeded)
            await _dialogs.ShowInfoAsync("Перезагрузка не запущена", $"Windows вернула код {result.ExitCode}. {result.Error.Trim()}".TrimEnd());
    }

    [RelayCommand]
    private void DismissReboot() => State.RebootRequired = false;
}
