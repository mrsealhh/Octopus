using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Octopus.App.Common;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Localization;
using TKCode.Arc.Motion;

namespace Octopus.App.Onboarding;

/// <summary>
/// Interactive dual-ring agent ecosystem orbit displayed on the fullscreen Welcome screen:
/// the Octopus mascot floats at the center over a soft pulsing radial aurora, surrounded by 8 real
/// vector agent logos rotating gently on two counter-turning rings. Hover pauses cleanly, clicking any
/// agent highlights it and shows its summary pill below, and animation stops automatically when hidden,
/// detached, or under <see cref="ArcMotionLevel.Reduced"/> / <see cref="ArcMotionLevel.Off"/>.
/// </summary>
public sealed class AgentOrbitShowcase : UserControl
{
    private static readonly Lazy<Bitmap?> SharedLogoBitmap = new(() =>
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Octopus/Assets/Icon/logo.png"));
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            // Fallback safe in design tools without embedded assets.
            return null;
        }
    });

    private sealed record OrbitAgent(
        string Id,
        string Name,
        int Ring,
        double BaseAngle,
        bool SupportsAcp,
        string ZhDesc,
        string EnDesc);

    private static readonly OrbitAgent[] Agents =
    [
        new("claude", "Claude Code", 0, 0.35, true, "Anthropic 编码智能体 · 原生 ACP 界面", "Anthropic coding agent · Native ACP GUI"),
        new("codex", "Codex CLI", 0, 1.92, true, "OpenAI 终端与图形双模智能体", "OpenAI dual-mode coding agent"),
        new("gemini", "Gemini CLI", 0, 3.50, true, "Google 超长上下文代码协作智能体", "Google long-context coding agent"),
        new("cursor", "Cursor Agent", 0, 5.05, true, "无缝衔接 Cursor 智能体工作流", "Seamless Cursor agent workflow"),
        new("copilot", "GitHub Copilot", 1, 0.75, true, "GitHub 原生代码审查与任务智能体", "GitHub native coding & review agent"),
        new("opencode", "OpenCode", 1, 2.35, true, "开源多模型终端与 ACP 编程助手", "Open-source multi-model coding agent"),
        new("qwen", "Qwen Code", 1, 3.90, true, "通义千问开源代码大模型智能体", "Alibaba Qwen coding agent CLI"),
        new("aider", "Aider", 1, 5.45, false, "经典 Git 结对编程终端智能体", "Classic Git pair-programming CLI"),
    ];

    private const double StageWidth = 376;
    private const double StageHeight = 384;
    private const double CenterX = StageWidth / 2.0;
    private const double CenterY = 168.0;
    private const double InnerRadius = 98.0;
    private const double OuterRadius = 152.0;
    private const double NodeSize = 40.0;

    private sealed class NodeSlot(OrbitAgent agent, Avalonia.Controls.Button button, Border frame, TranslateTransform offset)
    {
        public OrbitAgent Agent { get; } = agent;
        public Avalonia.Controls.Button Button { get; } = button;
        public Border Frame { get; } = frame;
        public TranslateTransform Offset { get; } = offset;
        public IDisposable? BorderBinding { get; set; }
    }

    private readonly List<NodeSlot> _nodes = [];
    private readonly Border _centerDisc;
    private readonly TranslateTransform _centerBob = new();
    private readonly Ellipse _auraGlow;
    private readonly TextBlock _detailName;
    private readonly Border _detailAcpBadge;
    private readonly TextBlock _detailDesc;
    private DispatcherTimer? _timer;
    private DateTime _lastTickUtc;
    private double _elapsedSeconds;
    private bool _attached;
    private bool _pointerInside;
    private string _selectedId = "claude";

    static AgentOrbitShowcase()
    {
        IsVisibleProperty.Changed.AddClassHandler<AgentOrbitShowcase>((c, _) => c.SyncTimer());
    }

    public AgentOrbitShowcase()
    {
        Width = StageWidth;
        Height = StageHeight;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        var root = new Panel
        {
            Width = StageWidth,
            Height = StageHeight,
            ClipToBounds = false,
        };

        var canvas = new Canvas
        {
            Width = StageWidth,
            Height = StageHeight,
            ClipToBounds = false,
        };

        // Soft warm coral-to-accent ambient radial glow behind the mascot
        _auraGlow = new Ellipse
        {
            Width = 250,
            Height = 250,
            IsHitTestVisible = false,
            Fill = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x46, 0xFF, 0x7A, 0x38), 0.0),
                    new GradientStop(Color.FromArgb(0x1E, 0x6C, 0x93, 0xFF), 0.52),
                    new GradientStop(Color.FromArgb(0x00, 0x6C, 0x93, 0xFF), 1.0),
                },
            },
        };
        Canvas.SetLeft(_auraGlow, CenterX - 125);
        Canvas.SetTop(_auraGlow, CenterY - 125);
        canvas.Children.Add(_auraGlow);

        // Inner dashed ring
        var innerRing = new Ellipse
        {
            Width = InnerRadius * 2,
            Height = InnerRadius * 2,
            StrokeThickness = 1,
            StrokeDashArray = [4, 4],
            Opacity = 0.65,
            IsHitTestVisible = false,
        };
        ArcTokens.Bind(innerRing, Shape.StrokeProperty, ArcDesignTokenKind.Border);
        Canvas.SetLeft(innerRing, CenterX - InnerRadius);
        Canvas.SetTop(innerRing, CenterY - InnerRadius);
        canvas.Children.Add(innerRing);

        // Outer solid ring
        var outerRing = new Ellipse
        {
            Width = OuterRadius * 2,
            Height = OuterRadius * 2,
            StrokeThickness = 1,
            Opacity = 0.45,
            IsHitTestVisible = false,
        };
        ArcTokens.Bind(outerRing, Shape.StrokeProperty, ArcDesignTokenKind.Border);
        Canvas.SetLeft(outerRing, CenterX - OuterRadius);
        Canvas.SetTop(outerRing, CenterY - OuterRadius);
        canvas.Children.Add(outerRing);

        // Center luminous squircle with real Octopus mascot
        var logoImage = new Image
        {
            Width = 78,
            Height = 78,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Source = SharedLogoBitmap.Value,
        };
        RenderOptions.SetBitmapInterpolationMode(logoImage, BitmapInterpolationMode.HighQuality);

        _centerDisc = new Border
        {
            Width = 104,
            Height = 104,
            CornerRadius = new CornerRadius(28),
            BorderThickness = new Thickness(1.2),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetY = 14,
                Blur = 36,
                Spread = 0,
                Color = Color.FromArgb(0x36, 0x00, 0x00, 0x00),
            }),
            RenderTransform = _centerBob,
            Child = logoImage,
        };
        ArcTokens.Bind(_centerDisc, Border.BackgroundProperty, ArcDesignTokenKind.Surface);
        ArcTokens.Bind(_centerDisc, Border.BorderBrushProperty, ArcDesignTokenKind.Border);
        Canvas.SetLeft(_centerDisc, CenterX - 52);
        Canvas.SetTop(_centerDisc, CenterY - 52);
        canvas.Children.Add(_centerDisc);

        // 8 orbiting agent icon nodes
        foreach (var agent in Agents)
        {
            var offset = new TranslateTransform();
            var icon = new AgentIcon
            {
                AgentId = agent.Id,
                AgentName = agent.Name,
                Size = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var frame = new Border
            {
                Width = NodeSize,
                Height = NodeSize,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1.2),
                BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetY = 6,
                    Blur = 18,
                    Color = Color.FromArgb(0x28, 0x00, 0x00, 0x00),
                }),
                Child = icon,
            };
            ArcTokens.Bind(frame, Border.BackgroundProperty, ArcDesignTokenKind.Surface);
            var borderBinding = ArcTokens.Bind(frame, Border.BorderBrushProperty, ArcDesignTokenKind.Border);

            var btn = new Avalonia.Controls.Button
            {
                Width = NodeSize,
                Height = NodeSize,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Content = frame,
                RenderTransform = offset,
            };
            Avalonia.Automation.AutomationProperties.SetName(btn, agent.Name);
            Tooltip.SetTip(btn, agent.Name);
            var capturedId = agent.Id;
            btn.Click += (_, _) => SelectAgent(capturedId);

            Canvas.SetLeft(btn, CenterX - NodeSize / 2.0);
            Canvas.SetTop(btn, CenterY - NodeSize / 2.0);
            canvas.Children.Add(btn);
            _nodes.Add(new NodeSlot(agent, btn, frame, offset) { BorderBinding = borderBinding });
        }

        root.Children.Add(canvas);

        // Bottom frosted detail pill showing selected agent info
        _detailName = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ArcTokens.Bind(_detailName, TextBlock.ForegroundProperty, ArcDesignTokenKind.Foreground);

        var acpText = new TextBlock
        {
            Text = "ACP",
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ArcTokens.Bind(acpText, TextBlock.ForegroundProperty, ArcDesignTokenKind.AccentStrong);

        _detailAcpBadge = new Border
        {
            Padding = new Thickness(6, 1.5),
            CornerRadius = new CornerRadius(999),
            VerticalAlignment = VerticalAlignment.Center,
            Child = acpText,
        };
        ArcTokens.Bind(_detailAcpBadge, Border.BackgroundProperty, ArcDesignTokenKind.AccentSubtle);

        _detailDesc = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 232,
        };
        ArcTokens.Bind(_detailDesc, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);

        var detailPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetY = 8,
                Blur = 24,
                Color = Color.FromArgb(0x26, 0x00, 0x00, 0x00),
            }),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { _detailName, _detailAcpBadge, _detailDesc },
            },
        };
        ArcTokens.Bind(detailPill, Border.BackgroundProperty, ArcDesignTokenKind.Surface);
        ArcTokens.Bind(detailPill, Border.BorderBrushProperty, ArcDesignTokenKind.Border);
        root.Children.Add(detailPill);

        PointerEntered += (_, _) => _pointerInside = true;
        PointerExited += (_, _) => _pointerInside = false;

        Content = root;
        UpdatePositions();
        UpdateSelectionVisuals();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ArcLanguage.Changed += OnLanguageChanged;
        UpdateSelectionVisuals();
        SyncTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ArcLanguage.Changed -= OnLanguageChanged;
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(UpdateSelectionVisuals);

    private void SelectAgent(string id)
    {
        _selectedId = id;
        UpdateSelectionVisuals();
    }

    private void UpdateSelectionVisuals()
    {
        var selected = Agents.FirstOrDefault(a => a.Id == _selectedId) ?? Agents[0];
        var isZh = ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        _detailName.Text = selected.Name;
        _detailAcpBadge.IsVisible = selected.SupportsAcp;
        _detailDesc.Text = isZh ? selected.ZhDesc : selected.EnDesc;

        foreach (var node in _nodes)
        {
            var isSelected = node.Agent.Id == _selectedId;
            node.BorderBinding?.Dispose();
            node.BorderBinding = null;
            if (isSelected)
            {
                node.Frame.BorderBrush = new SolidColorBrush(Color.Parse("#FF7A38"));
                node.Frame.BorderThickness = new Thickness(1.8);
            }
            else
            {
                node.BorderBinding = ArcTokens.Bind(node.Frame, Border.BorderBrushProperty, ArcDesignTokenKind.Border);
                node.Frame.BorderThickness = new Thickness(1.2);
            }
        }
    }

    private void UpdatePositions()
    {
        foreach (var node in _nodes)
        {
            var radius = node.Agent.Ring == 0 ? InnerRadius : OuterRadius;
            var speed = node.Agent.Ring == 0 ? 0.14 : -0.095;
            var angle = node.Agent.BaseAngle + _elapsedSeconds * speed;
            node.Offset.X = Math.Cos(angle) * radius;
            node.Offset.Y = Math.Sin(angle) * radius;
        }

        if (ArcMotion.GetEffectiveLevel(this) == ArcMotionLevel.Full)
        {
            _centerBob.Y = Math.Sin(_elapsedSeconds * 1.4) * 4.0;
            _auraGlow.Opacity = 0.78 + Math.Sin(_elapsedSeconds * 1.1) * 0.18;
        }
        else
        {
            _centerBob.Y = 0;
            _auraGlow.Opacity = 0.85;
        }
    }

    private void SyncTimer()
    {
        var shouldRun = _attached && IsVisible && ArcMotion.GetEffectiveLevel(this) == ArcMotionLevel.Full;
        if (shouldRun)
        {
            if (_timer is null)
            {
                _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, OnTick);
            }
            if (!_timer.IsEnabled)
            {
                _lastTickUtc = DateTime.UtcNow;
                _timer.Start();
            }
        }
        else
        {
            StopTimer();
            UpdatePositions();
        }
    }

    private void StopTimer()
    {
        if (_timer is { IsEnabled: true })
        {
            _timer.Stop();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_attached || !IsVisible || ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full)
        {
            StopTimer();
            return;
        }
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0, 0.08);
        _lastTickUtc = now;
        if (!_pointerInside)
        {
            _elapsedSeconds += dt;
        }
        UpdatePositions();
    }
}
