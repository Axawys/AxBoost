using System.Windows;
using System.Windows.Controls;
using AxBoost.App.ViewModels;

namespace AxBoost.App.Views;

public partial class HomeView : UserControl
{
    private CancellationTokenSource? _monitoring;

    public HomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => _monitoring?.Cancel();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not HomeViewModel home) return;

        _monitoring?.Cancel();
        using var monitoring = new CancellationTokenSource();
        _monitoring = monitoring;
        try { await home.MonitorAsync(monitoring.Token); }
        catch (OperationCanceledException) when (monitoring.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_monitoring, monitoring)) _monitoring = null;
        }
    }
}
