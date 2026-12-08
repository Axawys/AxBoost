using AxBoost.App.Services;
using AxBoost.App.ViewModels;
using AxBoost.Core.Catalog;
using AxBoost.Core.Cleanup;
using AxBoost.Core.Scanning;
using AxBoost.Core.Tweaks;
using AxBoost.Core.SystemInfo;
using AxBoost.Core.Actions;
using AxBoost.Core.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace AxBoost.Tests;

public class ScanningTests
{
    [Fact]
    public void Home_formats_used_and_free_space_with_one_unit()
    {
        const long gigabyte = 1024L * 1024 * 1024;
        var storage = new StorageUsage(16 * gigabyte, (long)(5.56 * gigabyte));

        Assert.Equal("10,4/5,6 ГБ", HomeViewModel.FormatUsage(storage));
    }

    [Fact]
    public void Home_offers_cleanup_and_acceleration_for_high_resource_usage()
    {
        var navigation = new NavigationService();
        var page = new HomeViewModel(navigation);
        Type? destination = null;
        navigation.NavigationRequested += type => destination = type;

        page.UpdateRecommendations(92, 85, 90);
        Assert.Equal(2, page.Recommendations.Count(item => item.Text is not null));
        page.UpdateRecommendations(92, 85, 90);
        page.UpdateRecommendations(92, 85, 90);
        var shown = page.Recommendations.Where(item => item.Text is not null).ToArray();
        Assert.Equal(3, shown.Length);
        Assert.Equal(2, shown[0].Text!.Split('\n').Length);
        Assert.Equal(2, shown[1].Text!.Split('\n').Length);
        Assert.Contains("92%", shown[2].Text);
        page.OpenRecommendationCommand.Execute(shown[0]);
        Assert.Equal(typeof(CleanupViewModel), destination);
        page.OpenRecommendationCommand.Execute(shown[2]);
        Assert.Equal(typeof(BoostViewModel), destination);

        page.UpdateRecommendations(70, 70, 70);
        Assert.All(page.Recommendations, item => Assert.Null(item.Text));
    }

    [Fact]
    public void Navigation_exposes_three_tabs_and_opens_history_without_adding_a_tab()
    {
        var sys = new TestSystem();
        var state = new AppState(null!);
        var navigation = new NavigationService();
        var catalog = TweakCatalog.LoadEmbedded();
        var history = new HistoryViewModel(catalog, sys.CreateEngine(), null!, null!, null!, navigation, state,
            NullLogger<HistoryViewModel>.Instance);
        var main = new MainViewModel(state, navigation, null!, null!, NullLogger<MainViewModel>.Instance,
            new HomeViewModel(navigation), CreateBoost(state), history, null!);

        Assert.Equal(new[] { "Главная", "Очистка", "Ускорение" }, main.Items.Select(item => item.Title));
        navigation.NavigateTo<HistoryViewModel>();
        Assert.Same(history, main.CurrentPage);
        Assert.DoesNotContain(main.Items, item => ReferenceEquals(history, item.Page));
    }

    [Fact]
    public void Suggestions_are_sorted_by_descending_impact_and_keep_equal_items_in_order()
    {
        TweakStatus Status(string id, TweakImpact impact, TweakState state = TweakState.NotApplied) =>
            new(new TweakDefinition { Id = id, Title = id, Description = id, Impact = impact }, state, null, true);
        var report = new ScanReport(new HardwareProfile(), [
            Status("low", TweakImpact.Low), Status("medium-a", TweakImpact.Medium),
            Status("applied", TweakImpact.High, TweakState.Applied), Status("high", TweakImpact.High),
            Status("medium-b", TweakImpact.Medium)]);

        Assert.Equal(new[] { "high", "medium-a", "medium-b", "low" }, report.Suggestions.Select(s => s.Tweak.Id));
    }

    [Fact]
    public void Scan_reports_available_manual_items_without_selecting_them()
    {
        TweakStatus Status(string id, TweakState state, bool recommended, string? reason = null, TweakRisk risk = TweakRisk.Safe) =>
            new(new TweakDefinition { Id = id, Title = id, Description = id, Risk = risk }, state, reason, recommended);
        var report = new ScanReport(new HardwareProfile(),
        [
            Status("suggestion", TweakState.NotApplied, true),
            Status("manual", TweakState.NotApplied, false),
            Status("optional", TweakState.NotApplied, true, risk: TweakRisk.Caution),
            Status("applied", TweakState.Applied, false),
            Status("unavailable", TweakState.NotApplied, false, "Не поддерживается"),
            Status("unknown", TweakState.Unknown, false),
            Status("absent", TweakState.NotApplicable, false)
        ]);

        Assert.Equal(new[] { "optional", "manual" }, report.ManualItems.Select(s => s.Tweak.Id));
        Assert.Equal("unknown", Assert.Single(report.UnknownItems).Tweak.Id);
        Assert.All(report.ManualItems, item => Assert.False(item.IsPreselected));
        Assert.Equal("suggestion", Assert.Single(report.Suggestions, s => s.IsPreselected).Tweak.Id);
    }

    [Fact]
    public void Boost_preserves_manual_choices_and_excludes_retired_removals()
    {
        var catalog = TweakCatalog.LoadEmbedded();
        TweakStatus Status(string id)
        {
            var tweak = catalog.Find(id)!;
            return new(tweak, TweakState.NotApplied, null, tweak.Recommended);
        }

        var page = CreateBoost(new AppState(null!));
        var report = new ScanReport(new HardwareProfile(),
            [Status("apps.outlook-new"), Status("apps.onedrive"), Status("apps.photos"), Status("apps.media-player")]);
        page.ShowReport(report);

        Assert.Equal(new[] { "apps.outlook-new", "apps.onedrive" }, page.Apps.Select(item => item.Tweak.Id));
        Assert.All(page.Apps, item => Assert.False(item.IsSelected));
        page.SelectRecommendedCommand.Execute(null);
        Assert.True(page.Apps[0].IsSelected);
        Assert.False(page.Apps[1].IsSelected);

        page.Apps[0].IsSelected = false;
        page.Apps[1].IsSelected = true;
        page.ShowReport(report);
        Assert.False(page.Apps[0].IsSelected);
        Assert.True(page.Apps[1].IsSelected);
        Assert.Equal(1, page.SelectedCount);
    }

    [Fact]
    public void Boost_selects_only_one_power_plan()
    {
        var catalog = TweakCatalog.LoadEmbedded();
        var high = catalog.Find("gaming.power-high")!;
        var ultimate = catalog.Find("gaming.power-ultimate")!;
        var page = CreateBoost(new AppState(null!));
        page.ShowReport(new ScanReport(new HardwareProfile(),
            [new(high, TweakState.NotApplied, null, true), new(ultimate, TweakState.NotApplied, null, false)]));

        var items = Assert.Single(page.Groups).Items;
        var recommended = Assert.Single(items, item => item.Tweak.Id == high.Id);
        var manual = Assert.Single(items, item => item.Tweak.Id == ultimate.Id);
        page.SelectRecommendedCommand.Execute(null);
        Assert.True(recommended.IsSelected);
        manual.IsSelected = true;
        Assert.False(recommended.IsSelected);
        Assert.Equal(1, page.SelectedCount);
    }

    private static BoostViewModel CreateBoost(AppState state) =>
        new(null!, null!, null!, state, new NavigationService(), null!, NullLogger<BoostViewModel>.Instance);

    [Fact]
    public async Task Game_mode_uses_the_windows_default_until_explicitly_disabled()
    {
        var sys = new TestSystem();
        var tweak = TweakCatalog.LoadEmbedded().Find("gaming.game-mode")!;
        var engine = sys.CreateEngine();
        Assert.Equal(TweakState.Applied, await engine.DetectAsync(tweak));
        Assert.Empty(sys.Registry.Values);

        sys.Registry.SetValue(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled", RegValue.DWord(0));
        Assert.Equal(TweakState.NotApplied, await engine.DetectAsync(tweak));
    }

    [Fact]
    public async Task Hags_uses_the_live_driver_state_when_there_is_no_registry_override()
    {
        var sys = new TestSystem();
        var tweak = TweakCatalog.LoadEmbedded().Find("gaming.hags")!;
        var engine = sys.CreateEngine();
        Assert.Equal(TweakState.NotApplied, await engine.DetectAsync(tweak));

        sys.Components.Present.Add(WindowsComponent.HagsEnabled);
        Assert.Equal(TweakState.Applied, await engine.DetectAsync(tweak));
        Assert.Empty(sys.Registry.Values);

        sys.Registry.SetValue(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", RegValue.DWord(1));
        Assert.Equal(TweakState.NotApplied, await engine.DetectAsync(tweak));
    }

    [Theory]
    [InlineData(false, false, TweakState.NotApplied)]
    [InlineData(true, false, TweakState.Applied)]
    [InlineData(false, true, TweakState.Applied)]
    public async Task Advertising_id_is_disabled_by_user_setting_or_machine_policy(
        bool disabledByUser, bool disabledByPolicy, TweakState expected)
    {
        var sys = new TestSystem();
        var tweak = TweakCatalog.LoadEmbedded().Find("privacy.advertising-id")!;
        sys.Registry.SetValue(@"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
            "Enabled", RegValue.DWord(disabledByUser ? 0u : 1u));
        if (disabledByPolicy)
            sys.Registry.SetValue(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", RegValue.DWord(1));

        Assert.Equal(expected, await sys.CreateEngine().DetectAsync(tweak));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registry_policy_denial_is_explained_and_already_disabled_policy_is_not_written(bool alreadyDisabled)
    {
        var sys = new TestSystem();
        var action = new RegistryValueAction
        {
            Path = @"HKCU\Software\AxBoost.Tests",
            Name = "TestPolicy",
            Value = "0"
        };
        sys.Registry.SetValue(action.Path, action.Name, RegValue.DWord(alreadyDisabled ? 0u : 1u));
        sys.Registry.DenyWrites = true;
        var tweak = TestSystem.Tweak(action);
        var engine = sys.CreateEngine();

        if (alreadyDisabled)
        {
            Assert.Equal(TweakState.Applied, await engine.DetectAsync(tweak));
            Assert.True((await engine.ApplyAsync(tweak)).Confirmed);
            return;
        }

        var error = await Assert.ThrowsAsync<TweakException>(() => engine.ApplyAsync(tweak));
        Assert.Contains("Windows запретила", error.Message);
        Assert.Contains(action.Name, error.Message);
        Assert.Null(sys.Backups.Get(tweak.Id));
        var detection = await engine.DetectDetailedAsync(tweak);
        Assert.Equal(TweakState.Unknown, detection.State);
        Assert.Contains("Windows запретила", detection.Error);
        sys.Registry.DenyWrites = false;
        await Assert.ThrowsAsync<TweakException>(() => engine.ApplyAsync(tweak));
        Assert.Equal("1", sys.Registry.GetValue(action.Path, action.Name)!.Data);
    }

    [Theory]
    [InlineData("interface.widgets")]
    [InlineData("apps.web-experience")]
    [InlineData("network.nagle")]
    [InlineData("services.search-indexer")]
    public void Retired_optimizations_are_absent_from_catalog(string id)
    {
        Assert.Null(TweakCatalog.LoadEmbedded().Find(id));
    }

    [Theory]
    [InlineData("apps.bing-news")]
    [InlineData("apps.office-hub")]
    [InlineData("apps.outlook-new")]
    [InlineData("apps.teams-personal")]
    [InlineData("apps.copilot-desktop")]
    [InlineData("apps.cortana")]
    [InlineData("apps.mixed-reality")]
    [InlineData("interface.background-apps")]
    [InlineData("gaming.game-dvr")]
    [InlineData("gaming.mouse-precision")]
    [InlineData("services.parental-controls")]
    public void Requested_defaults_are_selected_and_explain_lost_functionality(string id)
    {
        var tweak = TweakCatalog.LoadEmbedded().Find(id)!;
        var status = new TweakStatus(tweak, TweakState.NotApplied, null, tweak.Recommended);

        Assert.True(status.IsPreselected);
        Assert.Equal(TweakRisk.Caution, tweak.Risk);
        Assert.False(string.IsNullOrWhiteSpace(tweak.Warning));
    }

    [Fact]
    public void Other_optional_features_remain_manual_choices()
    {
        var catalog = TweakCatalog.LoadEmbedded();
        foreach (var id in new[] { "apps.movies-tv", "gaming.hags", "privacy.error-reporting", "gaming.power-ultimate", "apps.xbox-game-bar" })
        {
            var status = new TweakStatus(catalog.Find(id)!, TweakState.NotApplied, null, true);
            Assert.False(status.IsPreselected);
        }
    }

    [Fact]
    public void Explicit_default_does_not_select_applied_or_unavailable_features()
    {
        var tweak = TweakCatalog.LoadEmbedded().Find("apps.outlook-new")!;

        Assert.False(new TweakStatus(tweak, TweakState.Applied, null, true).IsPreselected);
        Assert.False(new TweakStatus(tweak, TweakState.NotApplicable, null, true).IsPreselected);
        Assert.False(new TweakStatus(tweak, TweakState.NotApplied, "Недоступно", true).IsPreselected);
        Assert.False(new TweakStatus(tweak, TweakState.NotApplied, null, false).IsPreselected);
    }
}
