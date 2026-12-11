using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Plugins.Runtime;
using TKCode.Arc;

namespace Octopus.App.Plugins.Settings;

/// <summary>One plugin diagnostic row rendered inside the Settings → Plugins → Performance watchdog tab.</summary>
public sealed partial class PluginPerformanceRowViewModel : ObservableObject
{
    private readonly Func<string, Task> _onReload;
    private readonly Func<string, Task> _onDisable;
    private readonly Action<string, bool> _onToggleOverlayPause;

    public PluginPerformanceRowViewModel(
        PluginDiagnosticSnapshot snapshot,
        Func<string, Task> onReload,
        Func<string, Task> onDisable,
        Action<string, bool> onToggleOverlayPause)
    {
        Id = snapshot.Id;
        Name = snapshot.Name;
        Version = snapshot.Version;
        _onReload = onReload;
        _onDisable = onDisable;
        _onToggleOverlayPause = onToggleOverlayPause;
        Apply(snapshot);
    }

    public string Id { get; }
    public string Name { get; }
    public string Version { get; }

    [ObservableProperty] public partial PluginHealthGrade Health { get; private set; }
    [ObservableProperty] public partial string HealthLabel { get; private set; } = "";
    [ObservableProperty] public partial BadgeTone HealthTone { get; private set; }
    [ObservableProperty] public partial string StateLabel { get; private set; } = "";
    [ObservableProperty] public partial string? HealthReason { get; private set; }
    public bool HasHealthReason => !string.IsNullOrWhiteSpace(HealthReason);
    public bool IsCritical => Health == PluginHealthGrade.Critical;

    [ObservableProperty] public partial string TurnsText { get; private set; } = "0";
    [ObservableProperty] public partial string AvgTurnText { get; private set; } = "0 ms";
    [ObservableProperty] public partial string LongestTurnText { get; private set; } = "0 ms";
    [ObservableProperty] public partial string MailboxText { get; private set; } = "0";
    [ObservableProperty] public partial string TimersText { get; private set; } = "0";
    [ObservableProperty] public partial string CoalescedText { get; private set; } = "0";
    [ObservableProperty] public partial string MemoryText { get; private set; } = "0 B";
    [ObservableProperty] public partial string? SlotsText { get; private set; }
    public bool HasSlotsText => !string.IsNullOrWhiteSpace(SlotsText);

    [ObservableProperty] public partial bool IsEnabled { get; private set; }
    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial bool IsBackgroundThrottled { get; private set; }
    [ObservableProperty] public partial bool HasOverlays { get; private set; }
    [ObservableProperty] public partial bool IsOverlayPaused { get; private set; }
    [ObservableProperty] public partial string OverlayActionLabel { get; private set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    public void Apply(PluginDiagnosticSnapshot s)
    {
        Health = s.Health;
        HealthLabel = PluginWatchdog.LabelOf(s.Health);
        HealthTone = PluginWatchdog.ToneOf(s.Health);
        HealthReason = s.HealthReason;
        OnPropertyChanged(nameof(HasHealthReason));
        OnPropertyChanged(nameof(IsCritical));

        StateLabel = s.HostState switch
        {
            PluginHostState.Running => PluginText.Get("运行中", "Running"),
            PluginHostState.Activating => PluginText.Get("启动中", "Starting"),
            PluginHostState.Crashed => PluginText.Get("崩溃重启中", "Crashed"),
            PluginHostState.Stopped => PluginText.Get("已停止", "Stopped"),
            PluginHostState.Failed => PluginText.Get("启动失败", "Failed"),
            _ => s.IsEnabled ? PluginText.Get("按需待命", "Lazy / Idle") : PluginText.Get("已停用", "Disabled"),
        };

        TurnsText = $"{s.Turns:N0}";
        AvgTurnText = PluginWatchdog.FormatDuration(s.AverageTurnMs);
        LongestTurnText = PluginWatchdog.FormatDuration(s.LongestTurnMs);
        MailboxText = $"{s.MailboxDepth:N0}";
        TimersText = $"{s.ActiveTimers}";
        CoalescedText = $"{s.CoalescedDropped:N0}";
        MemoryText = PluginWatchdog.FormatBytes(s.TrackedBytes);

        var slots = new List<string>(3);
        if (s.OverlayCount > 0)
        {
            var suffix = s.IsOverlayAutoPaused
                ? PluginText.Get("（已熔断）", " (auto-paused)")
                : s.IsOverlayPaused
                    ? PluginText.Get("（已暂停）", " (paused)")
                    : "";
            slots.Add(PluginText.Get($"覆盖层 {s.OverlayCount}{suffix}", $"Overlays {s.OverlayCount}{suffix}"));
        }
        if (s.TimelineSlotCount > 0)
        {
            slots.Add(PluginText.Get($"时间线插槽 {s.TimelineSlotCount}", $"Timeline slots {s.TimelineSlotCount}"));
        }
        if (s.SubscriptionCount > 0)
        {
            slots.Add(PluginText.Get($"事件订阅 {s.SubscriptionCount}", $"Events {s.SubscriptionCount}"));
        }
        SlotsText = slots.Count > 0 ? string.Join(" · ", slots) : null;
        OnPropertyChanged(nameof(HasSlotsText));

        IsEnabled = s.IsEnabled;
        IsRunning = s.HostState == PluginHostState.Running;
        IsBackgroundThrottled = s.IsBackgroundThrottled && s.ActiveTimers > 0;
        HasOverlays = s.OverlayCount > 0;
        IsOverlayPaused = s.IsOverlayPaused;
        OverlayActionLabel = s.IsOverlayPaused
            ? PluginText.Get("恢复覆盖层", "Resume overlay")
            : PluginText.Get("暂停覆盖层", "Pause overlay");
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await _onReload(Id); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DisableAsync()
    {
        if (IsBusy || !IsEnabled) return;
        IsBusy = true;
        try { await _onDisable(Id); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ToggleOverlayPause()
    {
        if (!HasOverlays) return;
        _onToggleOverlayPause(Id, !IsOverlayPaused);
    }
}
