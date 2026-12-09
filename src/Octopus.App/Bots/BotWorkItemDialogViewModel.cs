using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using TKCode.Arc;

namespace Octopus.App.Bots;

public sealed record BotWorkItemFollowUpDraft(
    string Cron,
    string? Prompt);

public sealed record BotWorkItemDraft(
    string Title,
    BotWorkItemStatus Status,
    string? Question,
    IReadOnlyList<string> Options,
    DateTimeOffset? StartAt = null,
    DateTimeOffset? DueAt = null,
    bool IsAllDay = false,
    BotWorkItemFollowUpDraft? FollowUp = null);

/// <summary>Localized display labels and wire keys for <see cref="BotWorkItemStatus"/>.</summary>
public static class BotWorkItemStatusFormatter
{
    public static string Label(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusWorking),
        BotWorkItemStatus.NeedsYou => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusNeedsYou),
        BotWorkItemStatus.Done => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusDone),
        BotWorkItemStatus.Canceled => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusCanceled),
        _ => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusPlanned),
    };

    public static string WireValue(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => "working",
        BotWorkItemStatus.NeedsYou => "needsYou",
        BotWorkItemStatus.Done => "done",
        BotWorkItemStatus.Canceled => "canceled",
        _ => "planned",
    };

    public static BotWorkItemStatus ParseWireValue(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "working" => BotWorkItemStatus.Working,
        "needsyou" or "needs_you" or "needs-you" => BotWorkItemStatus.NeedsYou,
        "done" => BotWorkItemStatus.Done,
        "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
        _ => BotWorkItemStatus.Planned,
    };

    public static IReadOnlyList<SelectOption> BuildSelectOptions() =>
    [
        new(WireValue(BotWorkItemStatus.Planned), Label(BotWorkItemStatus.Planned)),
        new(WireValue(BotWorkItemStatus.Working), Label(BotWorkItemStatus.Working)),
        new(WireValue(BotWorkItemStatus.NeedsYou), Label(BotWorkItemStatus.NeedsYou)),
        new(WireValue(BotWorkItemStatus.Done), Label(BotWorkItemStatus.Done)),
        new(WireValue(BotWorkItemStatus.Canceled), Label(BotWorkItemStatus.Canceled)),
    ];
}

/// <summary>ViewModel for creating or editing a <see cref="BotWorkItem"/> (with optional calendar schedule &amp; follow-up).</summary>
public sealed partial class BotWorkItemDialogViewModel : ObservableObject
{
    private const string CustomPresetKey = "custom";

    public BotWorkItemDialogViewModel(BotWorkItem? existing = null)
    {
        IsEdit = existing is not null;
        foreach (var opt in BotWorkItemStatusFormatter.BuildSelectOptions())
        {
            StatusOptions.Add(opt);
        }

        FollowUpPresetOptions.Add(new("0 10 * * *", AppLangResources.Get(AppLangResourceKind.BotWorkItemDialogFollowUpDaily10)));
        FollowUpPresetOptions.Add(new("0 9 * * 1-5", AppLangResources.Get(AppLangResourceKind.BotWorkItemDialogFollowUpWeekdays9)));
        FollowUpPresetOptions.Add(new("0 10,16 * * *", AppLangResources.Get(AppLangResourceKind.BotWorkItemDialogFollowUpTwiceDaily)));
        FollowUpPresetOptions.Add(new(CustomPresetKey, AppLangResources.Get(AppLangResourceKind.BotWorkItemDialogFollowUpCustom)));

        if (existing is not null)
        {
            Title = existing.Title;
            SelectedStatusKey = BotWorkItemStatusFormatter.WireValue(existing.Status);
            Question = existing.Question ?? "";
            OptionsText = existing.Options.Count > 0 ? string.Join("\n", existing.Options) : "";
            IsAllDay = existing.IsAllDay;
            StartText = FormatForInput(existing.StartAt, existing.IsAllDay);
            DueText = FormatForInput(existing.DueAt, existing.IsAllDay);
        }
        else
        {
            SelectedStatusKey = BotWorkItemStatusFormatter.WireValue(BotWorkItemStatus.Planned);
        }

        UpdateValidation();
    }

    public bool IsEdit { get; }
    public bool ShowFollowUpSection => !IsEdit;
    public ObservableCollection<SelectOption> StatusOptions { get; } = [];
    public ObservableCollection<SelectOption> FollowUpPresetOptions { get; } = [];

    public event EventHandler? ValidationChanged;

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string SelectedStatusKey { get; set; } = "planned";
    [ObservableProperty] public partial string Question { get; set; } = "";
    [ObservableProperty] public partial string OptionsText { get; set; } = "";
    [ObservableProperty] public partial string StartText { get; set; } = "";
    [ObservableProperty] public partial string DueText { get; set; } = "";
    [ObservableProperty] public partial bool IsAllDay { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCustomFollowUpCron))]
    public partial bool EnableFollowUp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCustomFollowUpCron))]
    public partial string SelectedFollowUpPreset { get; set; } = "0 10 * * *";

    [ObservableProperty] public partial string CustomFollowUpCron { get; set; } = "0 10 * * *";
    [ObservableProperty] public partial string FollowUpPrompt { get; set; } = "";
    [ObservableProperty] public partial bool CanConfirm { get; private set; }

    public bool ShowCustomFollowUpCron => EnableFollowUp && string.Equals(SelectedFollowUpPreset, CustomPresetKey, StringComparison.Ordinal);

    partial void OnTitleChanged(string value) => NotifyValidation();
    partial void OnStartTextChanged(string value) => NotifyValidation();
    partial void OnDueTextChanged(string value) => NotifyValidation();
    partial void OnEnableFollowUpChanged(bool value) => NotifyValidation();
    partial void OnSelectedFollowUpPresetChanged(string value) => NotifyValidation();
    partial void OnCustomFollowUpCronChanged(string value) => NotifyValidation();

    public BotWorkItemDraft? BuildResult()
    {
        var title = Title.Trim();
        if (title.Length == 0) return null;
        if (!TryParseOptionalDate(StartText, IsAllDay, isEnd: false, out var startAt)) return null;
        if (!TryParseOptionalDate(DueText, IsAllDay, isEnd: true, out var dueAt)) return null;

        BotWorkItemFollowUpDraft? followUp = null;
        if (!IsEdit && EnableFollowUp)
        {
            var cron = ResolveFollowUpCron();
            if (!CronExpression.TryParse(cron, out _)) return null;
            var prompt = string.IsNullOrWhiteSpace(FollowUpPrompt) ? null : FollowUpPrompt.Trim();
            followUp = new BotWorkItemFollowUpDraft(cron!, prompt);
        }

        var status = BotWorkItemStatusFormatter.ParseWireValue(SelectedStatusKey);
        var question = string.IsNullOrWhiteSpace(Question) ? null : Question.Trim();
        var options = ParseOptions(OptionsText);
        return new BotWorkItemDraft(title, status, question, options, startAt, dueAt, IsAllDay, followUp);
    }

    public static IReadOnlyList<string> ParseOptions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var parts = raw.Split(['\r', '\n', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> list = [with(capacity: parts.Length)];
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                list.Add(part);
            }
        }
        return list;
    }

    private string? ResolveFollowUpCron() =>
        string.Equals(SelectedFollowUpPreset, CustomPresetKey, StringComparison.Ordinal)
            ? CustomFollowUpCron.Trim()
            : SelectedFollowUpPreset;

    private void NotifyValidation()
    {
        UpdateValidation();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateValidation()
    {
        var valid = !string.IsNullOrWhiteSpace(Title)
            && TryParseOptionalDate(StartText, IsAllDay, isEnd: false, out _)
            && TryParseOptionalDate(DueText, IsAllDay, isEnd: true, out _);
        if (valid && !IsEdit && EnableFollowUp)
        {
            valid = CronExpression.TryParse(ResolveFollowUpCron(), out _);
        }
        CanConfirm = valid;
    }

    internal static bool TryParseOptionalDate(string? raw, bool allDay, bool isEnd, out DateTimeOffset? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var text = raw.Trim();
        if (DateOnly.TryParseExact(text, ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            var dt = isEnd && !allDay
                ? dateOnly.ToDateTime(new TimeOnly(18, 0))
                : (isEnd ? dateOnly.ToDateTime(new TimeOnly(23, 59)) : dateOnly.ToDateTime(new TimeOnly(9, 0)));
            var unspecified = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            result = new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
            return true;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var withOffset)
            && (text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 9))
        {
            result = withOffset;
            return true;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var local))
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            result = new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
            return true;
        }
        return false;
    }

    private static string FormatForInput(DateTimeOffset? value, bool allDay)
    {
        if (value is not { } v) return "";
        var local = v.ToLocalTime();
        return allDay
            ? local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
