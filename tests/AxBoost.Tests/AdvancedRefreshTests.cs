using AxBoost.App.Services;
using AxBoost.App.ViewModels;
using AxBoost.Core.Actions;
using AxBoost.Core.Catalog;
using AxBoost.Core.Platform;
using AxBoost.Core.Scanning;
using AxBoost.Core.Startup;
using AxBoost.Core.SystemInfo;
using AxBoost.Core.Tweaks;
using Microsoft.Extensions.Logging.Abstractions;

namespace AxBoost.Tests;

public sealed class AdvancedRefreshTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Boost_lists_available_options_before_scan_finishes()
    {
        var sys = new TestSystem();
        var secondAction = new PausedDetection();
        var first = new TweakDefinition
        {
            Id = "test.first",
            Title = "Первый пункт",
            Description = "",
            Category = TweakCategory.Gaming,
            Actions = [new RegistryValueAction { Path = @"HKCU\Software\AxBoost.Tests\Streaming", Name = "Flag", Value = "1" }],
        };
        var second = TestSystem.Tweak(secondAction);
        var scanner = new Scanner(new TweakCatalog([first, second], []), sys.CreateEngine(),
            new HardwareProbe(sys.Registry, NullLogger<HardwareProbe>.Instance));
        var state = new AppState(scanner);
        var page = CreatePage(sys, state);

        var scan = page.OnNavigatedToAsync();
        try
        {
            await secondAction.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(page.IsScanning);
            Assert.False(state.IsBusy);
            Assert.InRange(page.ScanPercent, 1, 99);
            var row = Assert.Single(Items(page));
            Assert.Same(first, row.Tweak);
            row.IsSelected = true;
        }
        finally
        {
            secondAction.Finish.TrySetResult();
            await scan;
        }

        Assert.False(page.IsScanning);
        Assert.True(page.ExpandOptionsByDefault);
        Assert.Equal(2, Items(page).Count());
        Assert.True(Items(page).Single(item => item.Tweak == first).IsSelected);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Reopening_boost_page_reads_external_change_without_internal_version_increment()
    {
        var sys = new TestSystem();
        const string key = @"HKCU\Software\AxBoost.Tests\AdvancedRefresh";
        var tweak = new TweakDefinition
        {
            Id = "test.external-change",
            Title = "Внешнее изменение",
            Description = "Тест обновления страницы",
            Category = TweakCategory.Privacy,
            Actions = [new RegistryValueAction { Path = key, Name = "Flag", Value = "1" }],
        };
        var catalog = new TweakCatalog([tweak], []);
        var engine = sys.CreateEngine();
        var scanner = new Scanner(catalog, engine, new HardwareProbe(sys.Registry, NullLogger<HardwareProbe>.Instance));
        var state = new AppState(scanner);
        var page = CreatePage(sys, state);

        await page.OnNavigatedToAsync();
        Assert.Equal(tweak.Id, Assert.Single(Items(page)).Tweak.Id);
        sys.Registry.SetValue(key, "Flag", RegValue.DWord(1)); // Внешнее изменение: AppState не уведомлён.
        Assert.Equal(0, state.ChangeVersion);

        await page.OnNavigatedToAsync();
        Assert.Empty(Items(page));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Boost_page_reflects_apply_and_rollback()
    {
        var sys = new TestSystem();
        var tweak = TestSystem.Tweak(new RegistryValueAction
        {
            Path = @"HKCU\Software\AxBoost.Tests\SharedScan",
            Name = "Flag",
            Value = "1"
        });
        var catalog = new TweakCatalog([tweak], []);
        var engine = sys.CreateEngine();
        var scanner = new Scanner(catalog, engine, new HardwareProbe(sys.Registry, NullLogger<HardwareProbe>.Instance));
        var state = new AppState(scanner);
        var page = CreatePage(sys, state);

        await engine.ApplyAsync(tweak);
        state.MarkSystemChanged();
        await page.OnNavigatedToAsync();
        Assert.Empty(Items(page));

        await engine.RevertAsync(tweak);
        state.MarkSystemChanged();
        await page.OnNavigatedToAsync();
        Assert.Equal(tweak.Id, Assert.Single(Items(page)).Tweak.Id);
    }

    private static BoostViewModel CreatePage(TestSystem sys, AppState state) =>
        new(new StartupManager(sys.Registry, _ => ""), sys.Backups, null!, state, new NavigationService(), null!,
            NullLogger<BoostViewModel>.Instance);

    private static IEnumerable<BoostItemViewModel> Items(BoostViewModel page) =>
        page.Apps.Concat(page.Groups.SelectMany(group => group.Items));

    private sealed class PausedDetection : TweakAction
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ActionState> DetectAsync(PlatformServices p, CancellationToken ct)
        {
            Started.TrySetResult();
            await Finish.Task.WaitAsync(ct);
            return ActionState.NotApplied;
        }

        public override string Describe() => "Проверка с паузой";
        public override Task<string?> CaptureAsync(PlatformServices p, CancellationToken ct) => throw new NotSupportedException();
        public override Task ApplyAsync(PlatformServices p, CancellationToken ct) => throw new NotSupportedException();
        public override Task RevertAsync(PlatformServices p, string? captured, CancellationToken ct) => throw new NotSupportedException();
    }
}
