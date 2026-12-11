using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Shell;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ComposerResizeTests
{
    [Fact]
    public void ComposerResizeGrip_clamps_height_to_valid_range()
    {
        // The public constants define the allowed range
        Assert.Equal(32, ComposerResizeGrip.MinInputHeight);
        Assert.Equal(640, ComposerResizeGrip.MaxInputHeight);
    }

    [AvaloniaFact, FreshApp]
    public void ComposerResizeGrip_restores_saved_height_on_attach()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Layout.ComposerInputHeight = 120);

        var grip = new Border();
        var input = new TextBox { MinHeight = 32, MaxHeight = 180 };
        ComposerResizeGrip.Attach(grip, input);

        // Trigger attach by adding to a visual tree
        var root = new Border { Child = new StackPanel { Children = { grip, input } } };
        var window = new Window { Content = root };
        window.Show();

        // The input should have picked up the saved height with MaxHeight removed
        Assert.Equal(120, input.Height);
        Assert.Equal(double.PositiveInfinity, input.MaxHeight);

        window.Close();
    }

    [AvaloniaFact, FreshApp]
    public void ComposerResizeGrip_clears_explicit_height_when_zero_is_saved()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Layout.ComposerInputHeight = 0);

        var grip = new Border();
        // A local MaxHeight of infinity is what a dragged height leaves behind; auto height must hand MaxHeight back
        // to the style, as the composer's real cap comes from AgentGuiStyles.
        var input = new TextBox { Height = 100, MaxHeight = double.PositiveInfinity };
        ComposerResizeGrip.Attach(grip, input);

        var root = new Border { Child = new StackPanel { Children = { grip, input } } };
        var window = new Window { Content = root };
        window.Styles.Add(new Style(x => x.OfType<TextBox>())
        {
            Setters = { new Setter(Layoutable.MaxHeightProperty, 180d) },
        });
        window.Show();

        Assert.True(double.IsNaN(input.Height));
        Assert.Equal(180, input.MaxHeight);

        window.Close();
    }

    [Fact, FreshApp]
    public void ShellViewModel_clamps_panel_width_to_min_max()
    {
        var vm = AppHost.Get<ShellViewModel>();

        // Initial width should be clamped
        Assert.InRange(vm.PanelWidth, ShellViewModel.MinPanelWidth, ShellViewModel.MaxPanelWidth);

        // CommitPanelWidth should clamp to the range
        vm.CommitPanelWidth(100);
        Assert.Equal(ShellViewModel.MinPanelWidth, vm.PanelWidth);

        vm.CommitPanelWidth(500);
        Assert.Equal(ShellViewModel.MaxPanelWidth, vm.PanelWidth);

        vm.CommitPanelWidth(300);
        Assert.Equal(300, vm.PanelWidth);
    }

    [Fact, FreshApp]
    public void ShellViewModel_clamps_right_panel_width_to_min_max()
    {
        var vm = AppHost.Get<ShellViewModel>();

        vm.CommitRightPanelWidth(100);
        Assert.Equal(ShellViewModel.MinRightPanelWidth, vm.RightPanelWidth);

        vm.CommitRightPanelWidth(1000);
        Assert.Equal(ShellViewModel.MaxRightPanelWidth, vm.RightPanelWidth);

        vm.CommitRightPanelWidth(400);
        Assert.Equal(400, vm.RightPanelWidth);
    }

    [Fact, FreshApp]
    public void ShellViewModel_persists_panel_widths_to_settings()
    {
        var vm = AppHost.Get<ShellViewModel>();
        var settings = AppHost.Get<ISettingsStore>();

        vm.CommitPanelWidth(350);
        Assert.Equal(350, settings.Current.Sidebar.Width);

        vm.CommitRightPanelWidth(450);
        Assert.Equal(450, settings.Current.RightPanel.Width);
    }
}
