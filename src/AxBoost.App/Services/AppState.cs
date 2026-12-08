using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Input;
using AxBoost.Core.Scanning;
using AxBoost.Core.SystemInfo;

namespace AxBoost.App.Services;

/// <summary>Общее состояние приложения, которое видят все страницы.</summary>
public sealed partial class AppState(Scanner scanner) : ObservableObject
{
    private Task<HardwareProfile>? _hardware;

    [ObservableProperty]
    public partial bool RebootRequired { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? BusyText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancelBusy))]
    public partial ICommand? BusyCancelCommand { get; set; }

    public bool CanCancelBusy => BusyCancelCommand is not null;

    /// <summary>Увеличивается после каждого изменения системы, чтобы страницы знали, что пора перечитать состояние.</summary>
    public int ChangeVersion { get; private set; }

    public async Task<ScanReport> RefreshTweakStatusesAsync(Func<ScanStep, Task> onStep, CancellationToken ct)
    {
        if (_hardware is null || _hardware.IsFaulted || _hardware.IsCanceled)
            _hardware = scanner.ProbeHardwareAsync();
        var hardware = await _hardware.WaitAsync(ct);
        return await scanner.ScanAsync(hardware, ct: ct, onStep: onStep);
    }

    public void MarkSystemChanged() => ChangeVersion++;

    /// <summary>Показывает индикатор занятости. Вложенные вызовы допустимы: индикатор скроется после последнего.</summary>
    public IDisposable BeginBusy(string text, Action? cancel = null)
    {
        _busyDepth++;
        BusyText = text;
        IsBusy = true;
        var previous = BusyCancelCommand;
        BusyCancelCommand = cancel is null ? null : new RelayCommand(cancel);
        return new BusyScope(this, previous);
    }

    private int _busyDepth;

    private sealed class BusyScope(AppState state, ICommand? previousCancel) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            state.BusyCancelCommand = previousCancel;
            if (--state._busyDepth > 0)
                return;
            state.IsBusy = false;
            state.BusyText = null;
        }
    }
}
