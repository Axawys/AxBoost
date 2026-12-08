using System.Globalization;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AxBoost.App.Services;
using AxBoost.Core.Cleanup;

namespace AxBoost.App.ViewModels;

public sealed partial class HomeRecommendation(bool opensCleanup = false) : ObservableObject
{
    public bool OpensCleanup { get; } = opensCleanup;
    [ObservableProperty] public partial string? Text { get; set; }
}

public sealed partial class HomeViewModel(NavigationService navigation) : ObservableObject
{
    private readonly HomeRecommendation _diskRecommendation = new(opensCleanup: true);
    private readonly HomeRecommendation _memoryRecommendation = new();
    private readonly HomeRecommendation _cpuRecommendation = new();
    private int _highCpuSamples;

    public IEnumerable<HomeRecommendation> Recommendations
    {
        get
        {
            yield return _diskRecommendation;
            yield return _memoryRecommendation;
            yield return _cpuRecommendation;
        }
    }

    [ObservableProperty] public partial string MemoryText { get; set; } = "—";
    [ObservableProperty] public partial double MemoryPercent { get; set; }
    [ObservableProperty] public partial string DiskText { get; set; } = "—";
    [ObservableProperty] public partial double DiskPercent { get; set; }
    [ObservableProperty] public partial string CpuText { get; set; } = "—";
    [ObservableProperty] public partial double CpuPercent { get; set; }

    public async Task MonitorAsync(CancellationToken ct)
    {
        CpuTimes? previous = null;
        CpuText = "—";
        CpuPercent = 0;
        UpdateRecommendations(null, null, null);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var sample = await Task.Run(ReadSample, ct);
            ct.ThrowIfCancellationRequested();
            if (sample.Memory is { } memory)
            {
                MemoryText = FormatUsage(memory);
                MemoryPercent = memory.Percent;
            }

            if (sample.Disk is { } disk)
            {
                DiskText = FormatUsage(disk);
                DiskPercent = disk.Percent;
            }

            double? cpuPercent = null;
            if (previous is { } before && sample.Cpu is { } current)
            {
                var total = current.Kernel - before.Kernel + current.User - before.User;
                if (total > 0)
                {
                    CpuPercent = Math.Round(Math.Clamp(100 * (1 - (double)(current.Idle - before.Idle) / total), 0, 100));
                    CpuText = $"{CpuPercent:0}%";
                    cpuPercent = CpuPercent;
                }
            }

            previous = sample.Cpu;
            UpdateRecommendations(cpuPercent, sample.Memory?.Percent, sample.Disk?.Percent);
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static string FormatUsage(StorageUsage usage)
    {
        const double bytesPerGigabyte = 1024 * 1024 * 1024;
        return string.Create(CultureInfo.GetCultureInfo("ru-RU"),
            $"{usage.Used / bytesPerGigabyte:0.#}/{usage.Free / bytesPerGigabyte:0.#} ГБ");
    }

    internal void UpdateRecommendations(double? cpu, double? memory, double? disk)
    {
        const int requiredCpuSamples = 3;
        if (cpu >= 85)
            _highCpuSamples = Math.Min(requiredCpuSamples, _highCpuSamples + 1);
        else if (cpu is null or < 80 || _highCpuSamples < requiredCpuSamples)
            _highCpuSamples = 0;

        _diskRecommendation.Text = disk >= 90 ? "Диск почти заполнен.\nОсвободите место!" : null;
        _memoryRecommendation.Text = memory >= 85 ? "ОЗУ сильно загружена.\nУскорьте систему!" : null;
        _cpuRecommendation.Text = _highCpuSamples == requiredCpuSamples ? $"Ускорьте ПК — ЦП загружен на {cpu:0}%!" : null;
    }

    [RelayCommand]
    private void OpenRecommendation(HomeRecommendation recommendation)
    {
        if (recommendation.OpensCleanup)
            navigation.NavigateTo<CleanupViewModel>();
        else
            navigation.NavigateTo<BoostViewModel>();
    }

    private static Sample ReadSample()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var memoryUsage = GlobalMemoryStatusEx(ref memory)
            ? new StorageUsage((long)memory.TotalPhysical, (long)memory.AvailablePhysical)
            : null;
        var cpu = GetSystemTimes(out var idle, out var kernel, out var user) ? new CpuTimes(idle, kernel, user) : null;
        return new(memoryUsage, StorageUsage.ReadSystemDisk(), cpu);
    }

    private sealed record Sample(StorageUsage? Memory, StorageUsage? Disk, CpuTimes? Cpu);
    private sealed record CpuTimes(long Idle, long Kernel, long User);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
