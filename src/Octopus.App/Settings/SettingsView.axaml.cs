using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Common;
using Octopus.App.Composition;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings;

/// <summary>
/// The settings, shown as a full page over the main window's content. The shell creates one, sets
/// <see cref="InitialSection"/> when it wants a particular page, and removes it on <see cref="CloseRequested"/>.
/// </summary>
public partial class SettingsView : UserControl
{
    private Window? _hostWindow;
    private SettingsSearchResult? _pendingSearchTarget;
    private IDisposable? _pageBinding;

    public SettingsView()
        : this(initialSection: null)
    {
    }

    public SettingsView(string? initialSection)
    {
        InitialSection = initialSection;
        // Own model from the start: this view's bindings are typed to SettingsViewModel, and until it has a DataContext of
        // its own it would inherit the shell's, which they cannot read (an InvalidCastException in every binding).
        DataContext = ActivatorUtilities.CreateInstance<SettingsViewModel>(AppHost.Services);
        InitializeComponent();
        UpdateMacTitleBarSpacer();
    }

    /// <summary>Key of the section to show first: <c>agents</c>, <c>general</c>, <c>terminal</c>, <c>appearance</c>, <c>shortcuts</c>.</summary>
    public string? InitialSection { get; set; }

    /// <summary>Switches the already-open settings view to <paramref name="section"/>.</summary>
    public void ShowSection(string? section)
    {
        InitialSection = section;
        if (DataContext is SettingsViewModel viewModel)
        {
            viewModel.Show(section);
            Nav.SelectedKey = viewModel.SelectedKey;
            ScrollToTop();
        }
    }

    /// <summary>Raised by "Back to app" and by Escape.</summary>
    public event EventHandler? CloseRequested;

    protected void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not SettingsViewModel)
        {
            DataContext = ActivatorUtilities.CreateInstance<SettingsViewModel>(AppHost.Services);
        }
        var viewModel = (SettingsViewModel)DataContext!;
        viewModel.Show(InitialSection);
        // Bind PageHost after Show(InitialSection) selects the requested section so opening a non-default
        // section (e.g. "general" or "providers") never eagerly instantiates the default Agents page first.
        if (_pageBinding is null)
        {
            _pageBinding = PageHost.Bind(
                ContentControl.ContentProperty,
                CompiledBinding.Create((SettingsViewModel vm) => vm.Page, source: viewModel));
        }
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        AttachHostWindow(TopLevel.GetTopLevel(this) as Window);
        // Normally the model from the constructor; a view that was unloaded (its model let go) and is shown again needs a new one.
        if (DataContext is not SettingsViewModel)
        {
            DataContext = ActivatorUtilities.CreateInstance<SettingsViewModel>(AppHost.Services);
        }
        var viewModel = (SettingsViewModel)DataContext!;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.SearchTargetActivated += OnSearchTargetActivated;
        viewModel.NavigationChanged += OnNavigationChanged;
        viewModel.Show(InitialSection);
        if (_pageBinding is null)
        {
            _pageBinding = PageHost.Bind(
                ContentControl.ContentProperty,
                CompiledBinding.Create((SettingsViewModel vm) => vm.Page, source: viewModel));
        }
        BuildNavigation(viewModel);
        ArcLanguage.Changed += OnLanguageChanged;
        ScrollToTop();
        Focus();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        AttachHostWindow(null);
        _pendingSearchTarget = null;
        _pageBinding?.Dispose();
        _pageBinding = null;
        PageHost.Content = null;
        // Writes what is still being typed, then lets go of the pages.
        ArcLanguage.Changed -= OnLanguageChanged;
        if (DataContext is SettingsViewModel viewModel)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.SearchTargetActivated -= OnSearchTargetActivated;
            viewModel.NavigationChanged -= OnNavigationChanged;
            DataContext = null;
            viewModel.Dispose();
        }
    }

    private void AttachHostWindow(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window))
        {
            UpdateMacTitleBarSpacer();
            return;
        }
        _hostWindow?.PropertyChanged -= OnHostWindowPropertyChanged;
        _hostWindow = window;
        _hostWindow?.PropertyChanged += OnHostWindowPropertyChanged;
        UpdateMacTitleBarSpacer();
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
        {
            UpdateMacTitleBarSpacer();
        }
    }

    private void UpdateMacTitleBarSpacer()
    {
        if (MacTitleBarSpacer is null)
        {
            return;
        }
        MacTitleBarSpacer.IsVisible = OperatingSystem.IsMacOS() && _hostWindow?.WindowState != WindowState.FullScreen;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
        {
            return;
        }
        var isFindShortcut = e.Key == Key.F &&
            (OperatingSystem.IsMacOS()
                ? e.KeyModifiers.HasFlag(KeyModifiers.Meta)
                : e.KeyModifiers.HasFlag(KeyModifiers.Control));
        if (isFindShortcut)
        {
            SearchBox.Focus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                if (viewModel.IsSyncFromLocalOpen)
                {
                    viewModel.CloseSyncFromLocalCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                if (viewModel.IsDevicePickerOpen)
                {
                    viewModel.IsDevicePickerOpen = false;
                    e.Handled = true;
                    return;
                }
                if (viewModel.IsSearching)
                {
                    viewModel.ClearSearch();
                    e.Handled = true;
                    return;
                }
            }
            e.Handled = true;
            RequestClose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Page) && _pendingSearchTarget is null)
        {
            ScrollToTop();
        }
    }

    private void OnSearchTargetActivated(object? sender, SettingsSearchResult target)
    {
        _pendingSearchTarget = target;
        UiContext.PostToUi(() => ApplySearchTarget(target), DispatcherPriority.Loaded);
    }

    private void OnSearchSubmitted(object? sender, SearchSubmittedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel && viewModel.SearchResults.FirstOrDefault() is { } first)
        {
            viewModel.ActivateSearchResult(first);
        }
    }

    private void ApplySearchTarget(SettingsSearchResult target)
    {
        if (!ReferenceEquals(_pendingSearchTarget, target))
        {
            return;
        }
        _pendingSearchTarget = null;
        if (target.IsSectionOverview || target.MatchHints.Count == 0)
        {
            ContentScroll.Offset = default;
            return;
        }
        var match = FindTargetControl(ContentScroll, target);
        if (match is not null)
        {
            match.BringIntoView();
        }
        else
        {
            ContentScroll.Offset = default;
        }
    }

    private static Control? FindTargetControl(Control root, SettingsSearchResult target)
    {
        foreach (var control in root.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsVisible)
            {
                continue;
            }
            if (control is SettingsRow row && MatchesAnyHint(row.Header?.ToString(), target.MatchHints))
            {
                return row;
            }
            if (MatchesAnyHint(AutomationProperties.GetName(control), target.MatchHints))
            {
                return control;
            }
            if (control is TextBlock textBlock && MatchesAnyHint(textBlock.Text, target.MatchHints))
            {
                return textBlock.FindAncestorOfType<SettingsRow>() ?? (Control)textBlock;
            }
        }
        return null;
    }

    private static bool MatchesAnyHint(string? candidate, IReadOnlyList<string> hints)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }
        foreach (var hint in hints)
        {
            if (!string.IsNullOrWhiteSpace(hint) &&
                candidate.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A page always opens at its top (controls that take focus while the page is built must not scroll it).</summary>
    private void ScrollToTop() =>
        UiContext.PostToUi(() => ContentScroll.Offset = default, DispatcherPriority.Loaded);

    private void OnBackClick(object? sender, RoutedEventArgs e) => RequestClose();

    /// <summary>
    /// One sidebar section per navigation group, one page per settings section, from the view model (so the pages
    /// and the menu cannot disagree). Page titles follow the language through their bindings; group headings are
    /// plain strings, so a language change builds the sections again.
    /// </summary>
    private void BuildNavigation(SettingsViewModel viewModel)
    {
        Nav.Sections.Clear();
        foreach (var navGroup in viewModel.Groups)
        {
            var group = new SidebarSection { Header = navGroup.Header };
            foreach (var section in navGroup.Sections)
            {
                var item = new SidebarItem { Key = section.Key, Icon = Lucide.Geometry(section.Icon) };
                item.Bind(SidebarItem.LabelProperty, CompiledBinding.Create((SettingsSectionViewModel s) => s.Title, source: section));
                group.Items.Add(item);
            }
            Nav.Sections.Add(group);
        }
        Nav.SelectedKey = viewModel.SelectedKey;
    }

    private void OnNavigationChanged(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            UiContext.PostToUi(() => BuildNavigation(viewModel));
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            UiContext.PostToUi(() => BuildNavigation(viewModel));
        }
    }
}
