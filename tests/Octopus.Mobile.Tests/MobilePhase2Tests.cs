using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Phase 2 &amp; Phase 3 mobile ADE closure:
/// intent-first Changes/Diff review loop, Bot mobile calendar, and notification tiers / quiet hours.
/// </summary>
public sealed class MobilePhase2Tests
{
    [Theory]
    [InlineData(".env.production", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/App/appsettings.json", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/App/Octopus.Mobile.csproj", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("db/migrations/001_init.sql", ChangeImpactCategory.ConfigSensitive)]
    [InlineData(".github/workflows/ci.yml", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("src/Octopus.Mobile/Program.cs", ChangeImpactCategory.ConfigSensitive)]
    [InlineData("tests/Octopus.Mobile.Tests/FilesTests.cs", ChangeImpactCategory.Test)]
    [InlineData("web/src/auth.spec.ts", ChangeImpactCategory.Test)]
    [InlineData("docs/architecture.md", ChangeImpactCategory.DocsStyle)]
    [InlineData("README.md", ChangeImpactCategory.DocsStyle)]
    [InlineData("src/Octopus.Mobile/Hosts/HostsViewModel.cs", ChangeImpactCategory.CoreSource)]
    [InlineData("src/Octopus.Mobile/Shell/MainTabsPage.axaml", ChangeImpactCategory.CoreSource)]
    public void ChangeImpactClassifier_categorizes_core_tests_sensitive_and_docs_accurately(string path, ChangeImpactCategory expected)
    {
        Assert.Equal(expected, ChangeImpactClassifier.Classify(path));
        Assert.Equal(expected == ChangeImpactCategory.ConfigSensitive, ChangeImpactClassifier.IsSensitive(path));
    }

    [AvaloniaFact]
    public async Task ChangesPage_shows_intent_overview_category_filters_and_sends_review_feedback()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var project = phone.Workspace.Hosts[0].Projects[0];
        phone.Shell.ShowChanges(project, workspacePath: null);
        Phone.Settle();

        var page = phone.Top<ChangesPage>();
        var vm = Assert.IsType<ChangesViewModel>(page.DataContext);
        Assert.True(Phone.Until(() => !vm.IsLoading && vm.HasAnyRows));

        Assert.True(vm.ShowIntentSummary);
        Assert.True(vm.ShowReviewActionBar);
        Assert.True(page.FindControl<Control>("ChangesIntentPanel")!.IsVisible);
        Assert.True(page.FindControl<Control>("ChangesReviewActionBar")!.IsVisible);

        var totalBefore = vm.Rows.Count;
        // Filter by CoreSource or Test if present, then back to All.
        if (vm.HasCoreRows)
        {
            vm.SelectCategoryCommand.Execute("1");
            Assert.All(vm.Rows, r => Assert.Equal(ChangeImpactCategory.CoreSource, r.ImpactCategory));
        }
        vm.SelectCategoryCommand.Execute("0");
        Assert.Equal(totalBefore, vm.Rows.Count);

        // Open feedback sheet and send feedback to agent session.
        vm.OpenFeedbackCommand.Execute(null);
        Assert.True(vm.IsFeedbackOpen);
        vm.FeedbackText = "Please split this helper cleanly.";
        Assert.True(vm.CanSendFeedback);
        await vm.SendFeedbackCommand.ExecuteAsync(null);
        Phone.Settle();

        Assert.False(vm.IsFeedbackOpen);
        Assert.NotSame(page, phone.Shell.Top);
    }

    [AvaloniaFact]
    public async Task DiffPage_line_selection_surfaces_contextual_feedback_bar_and_sends_line_comment()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var project = phone.Workspace.Hosts[0].Projects[0];
        var changes = await phone.Workspace.GetChangesAsync(project, workspacePath: null);
        var firstFile = changes.Changes.First(c => !c.IsDirectory);

        phone.Shell.ShowDiff(project, workspacePath: null, firstFile);
        Phone.Settle();

        var page = phone.Top<DiffPage>();
        var vm = Assert.IsType<DiffViewModel>(page.DataContext);
        Assert.True(Phone.Until(() => !vm.IsLoading && vm.Lines.Count > 0));

        // Hunk line is not commentable; added/context line is commentable.
        var hunkLine = vm.Lines.FirstOrDefault(l => l.IsHunk);
        if (hunkLine is not null)
        {
            vm.SelectedLine = hunkLine;
            Assert.False(vm.HasSelectedCommentableLine);
        }

        var codeLine = vm.Lines.First(l => !l.IsHunk && !l.IsNote);
        vm.SelectedLine = codeLine;
        Phone.Pump();

        Assert.True(vm.HasSelectedCommentableLine);
        Assert.True(page.FindControl<Control>("DiffLineFeedbackBar")!.IsVisible);
        Assert.Contains(firstFile.Path, vm.SelectedLineContext);

        vm.OpenLineFeedbackCommand.Execute(null);
        Assert.True(vm.IsLineFeedbackOpen);
        vm.LineFeedbackText = "Add null guard here.";
        await vm.SendLineFeedbackCommand.ExecuteAsync(null);
        Phone.Settle();

        Assert.False(vm.IsLineFeedbackOpen);
        Assert.NotSame(page, phone.Shell.Top);
    }

    [AvaloniaFact]
    public async Task BotCalendarPage_projects_scheduled_items_shows_today_digest_in_Activity_and_marks_done()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var mainTabs = phone.Top<MainTabsPage>();
        var hostsVm = mainTabs.ViewModel;
        Phone.Pump();

        // Today's Bot follow-up digest surfaces in Tab 1 Activity.
        Assert.True(hostsVm.HasTodayFollowUps);
        var activityView = mainTabs.FindControl<ActivityTabView>("MainActivityView")!;
        Assert.True(activityView.FindControl<Control>("ActivityTodayAgendaCard")!.IsVisible);

        // Open BotCalendarPage via OpenBotCalendarCommand.
        hostsVm.OpenBotCalendarCommand.Execute(null);
        Phone.Settle();

        var calPage = phone.Top<BotCalendarPage>();
        var calVm = Assert.IsType<BotCalendarViewModel>(calPage.DataContext);
        Assert.Equal(7, calVm.WeekDays.Count);
        Assert.True(calVm.HasSelectedDayTasks);
        var firstTask = calVm.SelectedDayTasks[0];
        Assert.True(firstTask.HasProgress);
        Assert.True(firstTask.CanMarkDone);

        // Next week -> empty day; JumpToday -> returns to today's tasks.
        calVm.NextWeekCommand.Execute(null);
        Assert.False(calVm.HasSelectedDayTasks);
        calVm.JumpTodayCommand.Execute(null);
        Assert.True(calVm.HasSelectedDayTasks);

        // Mark item done resolves it and removes it from today's active items.
        await calVm.SelectedDayTasks[0].MarkDoneCommand.ExecuteAsync(null);
        Assert.Equal("done", firstTask.Item.Status);
    }

    [Fact]
    public void MobilePreferences_quiet_hours_and_notification_tier_evaluate_windows_and_persist()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-prefs-p3-{Guid.NewGuid():N}");
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            MobilePreferences.Current.Load(tempDir);
            Assert.Equal(MobileNotificationTier.All, MobilePreferences.Current.NotificationTier);
            Assert.False(MobilePreferences.Current.QuietHoursEnabled);
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 1, 23, 30, 0, TimeSpan.Zero)));

            // Overnight window 23:00–08:00.
            MobilePreferences.Current.QuietHoursEnabled = true;
            Assert.True(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 1, 23, 0, 0, TimeSpan.Zero)));
            Assert.True(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 2, 30, 0, TimeSpan.Zero)));
            Assert.True(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 7, 59, 0, TimeSpan.Zero)));
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 8, 0, 0, TimeSpan.Zero)));
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 14, 0, 0, TimeSpan.Zero)));
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 22, 59, 0, TimeSpan.Zero)));

            // Daytime window 13:00–15:00.
            MobilePreferences.Current.QuietHoursStartHour = 13;
            MobilePreferences.Current.QuietHoursEndHour = 15;
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 12, 59, 0, TimeSpan.Zero)));
            Assert.True(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 13, 0, 0, TimeSpan.Zero)));
            Assert.True(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 14, 59, 0, TimeSpan.Zero)));
            Assert.False(MobilePreferences.Current.IsInQuietHours(new DateTimeOffset(2026, 6, 2, 15, 0, 0, TimeSpan.Zero)));

            // Persist and reload.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.ActionRequiredOnly;
            MobilePreferences.Current.ResetToDefaults();
            MobilePreferences.Current.Load(tempDir);
            Assert.Equal(MobileNotificationTier.ActionRequiredOnly, MobilePreferences.Current.NotificationTier);
            Assert.True(MobilePreferences.Current.QuietHoursEnabled);
            Assert.Equal(13, MobilePreferences.Current.QuietHoursStartHour);
            Assert.Equal(15, MobilePreferences.Current.QuietHoursEndHour);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [AvaloniaFact]
    public void SettingsPage_binds_notification_tier_segmented_and_quiet_hours_switch()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone(useMainTabsRoot: true);
            phone.Shell.ShowSettings();
            Phone.Settle();

            var page = phone.Top<SettingsPage>();
            var vm = Assert.IsType<SettingsViewModel>(page.DataContext);

            Assert.NotNull(page.FindControl<Control>("NotificationTierSegmented"));
            Assert.NotNull(page.FindControl<Control>("QuietHoursSwitch"));
            Assert.Equal(3, vm.NotificationTierLabels.Count);
            Assert.True(vm.ShowCompletedToggle);
            Assert.True(vm.ShowApprovalFailedToggles);

            // Switch to ActionRequiredOnly: hides Completed row, keeps Approvals/Failed visible.
            vm.SelectedNotificationTierIndex = (int)MobileNotificationTier.ActionRequiredOnly;
            Phone.Pump();
            Assert.Equal(MobileNotificationTier.ActionRequiredOnly, MobilePreferences.Current.NotificationTier);
            Assert.False(vm.ShowCompletedToggle);
            Assert.True(vm.ShowApprovalFailedToggles);

            // Switch to Silent: hides all per-category rows.
            vm.SelectedNotificationTierIndex = (int)MobileNotificationTier.Silent;
            Phone.Pump();
            Assert.Equal(MobileNotificationTier.Silent, MobilePreferences.Current.NotificationTier);
            Assert.False(vm.ShowApprovalFailedToggles);

            // Toggle QuietHours.
            vm.QuietHoursEnabled = true;
            Assert.True(MobilePreferences.Current.QuietHoursEnabled);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }
}
