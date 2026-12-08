using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using AxBoost.App.Services;
using AxBoost.App.ViewModels;
using AxBoost.Core;
using AxBoost.Core.Backup;
using AxBoost.Core.Catalog;
using AxBoost.Core.Cleanup;
using AxBoost.Core.Platform;
using AxBoost.Core.Scanning;
using AxBoost.Core.Startup;
using AxBoost.Core.SystemInfo;
using AxBoost.Core.Tweaks;

namespace AxBoost.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private Mutex? _singleInstance;
    private Mutex? _legacySingleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Global\AxBoost.SingleInstance", out var isFirst);
        // Старые сборки могут пользоваться тем же хранилищем и проверяют только старое имя.
        if (isFirst)
            _legacySingleInstance = new Mutex(true, @"Global\Corelight.SingleInstance", out isFirst);
        if (!isFirst)
        {
            System.Windows.MessageBox.Show("AxBoost уже запущен.", "AxBoost", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

#if DEBUG
        // Тур читает систему и сохраняет снимки интерфейса.
        var tourDir = e.Args.FirstOrDefault(a => a.StartsWith("--tour=", StringComparison.Ordinal))?["--tour=".Length..];
#endif
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            System.Windows.MessageBox.Show(
                "Для изменения системных настроек нужны права администратора. Запустите программу от имени администратора.",
                "AxBoost", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        try { ProtectedDataDirectory.Initialize(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Windows.MessageBox.Show(
                $"Не удалось безопасно открыть каталог данных AxBoost. Проверьте владельца и права доступа.\n\n{ex.Message}",
                "AxBoost", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(AppPaths.LogDirectory, "log-.txt"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
            .CreateLogger();

        DispatcherUnhandledException += OnUnhandledException;
        var assembly = typeof(App).Assembly;
        var revision = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "SourceRevision")?.Value;
        Log.Information("Запуск AxBoost {Version}; ревизия {Revision}; Windows {Windows}; x64: {Is64Bit}",
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion, revision,
            Environment.OSVersion.Version, Environment.Is64BitOperatingSystem);
        TaskScheduler.UnobservedTaskException += (_, args) => Log.Error(args.Exception, "Необработанное исключение в фоновой задаче");

        _services = BuildServices();
        LogStartupProblems(_services);

        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
#if DEBUG
        if (tourDir is not null)
            window.Loaded += async (_, _) => await DebugTour.RunAsync(_services, window, tourDir);
#endif
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        Log.CloseAndFlush();
        _legacySingleInstance?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddSerilog());

        // Система
        services.AddSingleton<IRegistryAccess, WindowsRegistryAccess>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IServiceControl, WindowsServiceControl>();
        services.AddSingleton<IScheduledTaskControl, WindowsScheduledTaskControl>();
        services.AddSingleton<IAppxControl, WindowsAppxControl>();
        services.AddSingleton<IPowerControl, WindowsPowerControl>();
        services.AddSingleton<IOneDriveControl, WindowsOneDriveControl>();
        services.AddSingleton<ICopilotDesktopControl, WindowsCopilotDesktopControl>();
        services.AddSingleton<IComponentPresence, WindowsComponentPresence>();
        services.AddSingleton<PlatformServices>();

        // Ядро
        services.AddSingleton(_ => new JsonBackupStore(AppPaths.BackupFile));
        services.AddSingleton<IBackupStore>(sp => sp.GetRequiredService<JsonBackupStore>());
        services.AddSingleton(_ => TweakCatalog.LoadEmbedded());
        services.AddSingleton<TweakEngine>();
        services.AddSingleton<HardwareProbe>();
        services.AddSingleton<Scanner>();
        services.AddSingleton<RestorePointService>();
        services.AddSingleton<StartupManager>();
        services.AddSingleton<DiskCleanupService>();
        services.AddSingleton<IStorageInventory, StorageInventory>();

        // Приложение
        services.AddSingleton<AppState>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ApplyCoordinator>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<BoostViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<CleanupViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private static void LogStartupProblems(IServiceProvider services)
    {
        var log = services.GetRequiredService<ILogger<App>>();
        foreach (var rejected in services.GetRequiredService<TweakCatalog>().Rejected)
            log.LogWarning("Твик отклонён валидатором: {Reason}", rejected);

        var corrupt = services.GetRequiredService<JsonBackupStore>().CorruptCopyPath;
        if (corrupt is not null)
        {
            log.LogError("Файл бэкапа повреждён, копия сохранена в {Path}", corrupt);
            System.Windows.MessageBox.Show(
                $"Файл с историей изменений повреждён и не может быть прочитан. Его копия сохранена:\n{corrupt}\n\n" +
                "Откатить прошлые изменения через раздел «Отмена изменений» не получится. Точки восстановления доступны в Windows.",
                "AxBoost", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Необработанное исключение");
        System.Windows.MessageBox.Show(
            $"Произошла непредвиденная ошибка:\n{e.Exception.Message}\n\nПодробности записаны в журнал: {AppPaths.LogDirectory}",
            "AxBoost", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
