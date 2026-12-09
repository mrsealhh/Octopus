using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace Octopus.App.Onboarding;

/// <summary>
/// Fullscreen first-run onboarding overlay covering the desktop window: pairs LobeHub-inspired
/// <see cref="InkFluid"/> / <see cref="DotGrid"/> / <see cref="TextReveal"/> / <see cref="GlassCard"/> /
/// <see cref="AgentOrbitShowcase"/> visuals with Arc spring transitions (<see cref="MotionValue{T}"/>) and
/// <see cref="CelebrateButton"/> launch feedback, strictly honoring <see cref="ArcMotionLevel"/>.
/// </summary>
public partial class OnboardingView : UserControl
{
    private const double StepSlideOffset = 28.0;
    private static readonly TimeSpan ReducedFadeDuration = TimeSpan.FromMilliseconds(150);

    private OnboardingViewModel? _vm;
    private MotionValue<double>? _stepProgress;
    private TranslateTransform? _stepTranslate;
    private int _transitionGeneration;
    private double _startOffsetX;
    private bool _animateOffset;
    private bool _isAnimatingStep;
    private bool _launching;

    public OnboardingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        LaunchCelebrateButton.Action = HandleLaunchCelebrateAsync;
        AddHandler(KeyDownEvent, OnOnboardingKeyDown, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_vm is { IsWelcomeStep: true })
        {
            Dispatcher.UIThread.Post(() => WelcomeTitle.Replay(), DispatcherPriority.Loaded);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DisposeTransitions();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _vm?.StepTransitioned -= OnStepTransitioned;
        _vm = DataContext as OnboardingViewModel;
        _vm?.StepTransitioned += OnStepTransitioned;
    }

    private void OnStepperStepSelected(object? sender, StepperStepSelectedEventArgs e)
    {
        e.Handled = true;
        _vm?.NavigateToCompletedStepIndex(e.Index);
    }

    private void OnOnboardingKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is not { IsOpen: true, IsLayoutStep: true }) return;
        if (e.Key == Key.Left)
        {
            _vm.SelectClassicLayoutCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            _vm.SelectCodexLayoutCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnStepTransitioned(object? sender, int direction)
    {
        if (_vm is null) return;
        if (_vm.IsLaunchStep)
        {
            LaunchCelebrateButton.Reset();
        }
        if (_vm.IsWelcomeStep && direction != 0)
        {
            Dispatcher.UIThread.Post(() => WelcomeTitle.Replay(), DispatcherPriority.Render);
        }
        AnimateStepEntrance(direction);
    }

    private void AnimateStepEntrance(int direction)
    {
        var level = ArcMotion.GetEffectiveLevel(this);
        if (level == ArcMotionLevel.Off || !this.IsAttachedToVisualTree())
        {
            CancelAndResetStepTransition();
            return;
        }

        if (_stepProgress is null)
        {
            _stepProgress = new MotionValue<double>(this, 1.0, MotionVectors.Double);
            _stepProgress.Changed += ApplyStepFrame;
        }

        var full = level == ArcMotionLevel.Full;
        _animateOffset = full && direction != 0;
        _startOffsetX = _animateOffset ? (direction > 0 ? StepSlideOffset : -StepSlideOffset) : 0;

        if (_animateOffset)
        {
            _stepTranslate ??= new TranslateTransform();
            StepViewport.RenderTransform = _stepTranslate;
        }
        else
        {
            StepViewport.RenderTransform = null;
        }

        var generation = ++_transitionGeneration;
        _isAnimatingStep = true;
        _stepProgress.Jump(0.0);
        ApplyStepFrame(0.0);

        var spec = full
            ? MotionSpec.Spring(ArcSpring.Settle)
            : MotionSpec.Tween(ReducedFadeDuration, ArcEasings.Enter);
        Dispatcher.UIThread.Post(() => RunStepTransitionAsync(generation, spec), DispatcherPriority.Render);
    }

    private async void RunStepTransitionAsync(int generation, MotionSpec spec)
    {
        if (generation != _transitionGeneration || !_isAnimatingStep || _stepProgress is not { } progress)
        {
            return;
        }
        var arrived = await progress.AnimateTo(1.0, spec);
        if (arrived && generation == _transitionGeneration)
        {
            RestStepViewport();
        }
    }

    private void ApplyStepFrame(double value)
    {
        if (!_isAnimatingStep) return;
        var t = Math.Clamp(value, 0.0, 1.0);
        StepViewport.Opacity = t;
        if (_animateOffset && _stepTranslate is not null)
        {
            _stepTranslate.X = _startOffsetX * (1.0 - t);
        }
    }

    private void CancelAndResetStepTransition()
    {
        _transitionGeneration++;
        _stepProgress?.Stop();
        RestStepViewport();
    }

    private void RestStepViewport()
    {
        _isAnimatingStep = false;
        StepViewport.Opacity = 1.0;
        StepViewport.RenderTransform = null;
        _stepTranslate?.X = 0;
    }

    private void DisposeTransitions()
    {
        CancelAndResetStepTransition();
        if (_stepProgress is not null)
        {
            _stepProgress.Changed -= ApplyStepFrame;
            _stepProgress.Dispose();
            _stepProgress = null;
        }
    }

    private async Task HandleLaunchCelebrateAsync()
    {
        if (_vm is null || _launching) return;
        _launching = true;
        try
        {
            var started = _vm.TryLaunchAndCommit(closeImmediately: false);
            if (!started)
            {
                throw new InvalidOperationException(_vm.LaunchError ?? "Launch failed.");
            }
            var level = ArcMotion.GetEffectiveLevel(this);
            if (level == ArcMotionLevel.Off)
            {
                _vm.CompleteDismissAfterLaunch();
                return;
            }
            // Let CelebrateButton kick and burst confetti visibly, then dismiss onboarding smoothly.
            _ = DismissAfterCelebrationAsync(_vm, level == ArcMotionLevel.Full ? 580 : 220);
        }
        finally
        {
            _launching = false;
        }
    }

    private static async Task DismissAfterCelebrationAsync(OnboardingViewModel vm, int delayMs)
    {
        await Task.Delay(delayMs);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (vm.IsOpen) vm.CompleteDismissAfterLaunch();
        });
    }
}
