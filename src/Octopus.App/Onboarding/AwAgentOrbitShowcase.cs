using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Onboarding;

/// <summary>
/// Interactive dual-ring agent ecosystem orbit displayed on the fullscreen Welcome screen
/// (1:1 port of Avalonia <c>AgentOrbitShowcase</c>): the Octopus mascot floats at the center over
/// a soft pulsing radial aurora, surrounded by 8 real vector agent logos rotating gently on two
/// counter-turning rings. Hover pauses cleanly, clicking any agent highlights it in coral accent
/// and shows its frosted detail pill below, and animation stops automatically when unmounted or
/// under reduced motion.
/// </summary>
public sealed class AwAgentOrbitShowcase : Component
{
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

    public const double StageWidth = 376.0;
    public const double StageHeight = 384.0;
    private const double CenterX = StageWidth / 2.0;
    private const double CenterY = 168.0;
    private const double InnerRadius = 98.0;
    private const double OuterRadius = 152.0;
    private const double NodeSize = 40.0;

    private readonly Action<DrawingSurfacePaintContext> _drawRings;
    private float _elapsed;
    private float _auraOpacity = 0.85f;
    private bool _pointerInside;
    private string _selectedId = "claude";

    public AwAgentOrbitShowcase()
    {
        _drawRings = DrawRingsAndAura;
    }

    private MotionHandle ElapsedMotion => __GetMotionHandle(0, 1);

    protected override void __WriteMotionSlotField(int slot, float value)
    {
        if (slot == 0)
        {
            _elapsed = value;
            if (IsMounted)
            {
                Invalidate();
            }

            return;
        }

        base.__WriteMotionSlotField(slot, value);
    }

    protected override float __ReadMotionSlotField(int slot) =>
        slot == 0 ? _elapsed : base.__ReadMotionSlotField(slot);

    public bool ReduceMotion { get; set; }

    public string SelectedAgentId => _selectedId;

    public void SelectAgent(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || string.Equals(_selectedId, id, StringComparison.Ordinal))
        {
            return;
        }

        _selectedId = id;
        if (IsMounted)
        {
            Invalidate();
        }
    }

    protected override void OnMount()
    {
        AwOnboardingStyles.EnsureRegistered();
        AppLangResources.LanguageChanged += OnLanguageChanged;
        SyncMotion();
    }

    protected override void OnUnmount()
    {
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        ElapsedMotion.Stop();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwAgentOrbitShowcase o && o.ReduceMotion == ReduceMotion;

    protected override void AdoptProps(Component other)
    {
        var next = (AwAgentOrbitShowcase)other;
        if (ReduceMotion != next.ReduceMotion)
        {
            ReduceMotion = next.ReduceMotion;
            if (IsMounted)
            {
                SyncMotion();
                Invalidate();
            }
        }
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }

    private bool NeedsAnimation() =>
        IsMounted && !_pointerInside && !ReduceMotion && !AwThemeEffectsState.Current.IsReduceMotionEnabled;

    private void SyncMotion()
    {
        if (!NeedsAnimation())
        {
            ElapsedMotion.Stop();
            return;
        }

        if (!ElapsedMotion.IsAnimating)
        {
            StartNextCycle();
        }
    }

    private void StartNextCycle()
    {
        if (!NeedsAnimation())
        {
            return;
        }

        ElapsedMotion.TweenTo(ElapsedMotion.Peek() + 20f, 20f, StartNextCycle);
    }

    protected override Node Build()
    {
        var reduceMotion = ReduceMotion || AwThemeEffectsState.Current.IsReduceMotionEnabled;
        var elapsed = (double)_elapsed;
        var centerBobY = reduceMotion ? 0.0 : Math.Sin(elapsed * 1.4) * 4.0;
        _auraOpacity = reduceMotion ? 0.85f : (float)(0.78 + Math.Sin(elapsed * 1.1) * 0.18);

        var selected = Agents[0];
        for (var i = 0; i < Agents.Length; i++)
        {
            if (string.Equals(Agents[i].Id, _selectedId, StringComparison.Ordinal))
            {
                selected = Agents[i];
                break;
            }
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var stage = new Div
        {
            Class = "octo-onb-orbit-stage",
            OnPointerEnter = _ =>
            {
                _pointerInside = true;
                SyncMotion();
            },
            OnPointerLeave = _ =>
            {
                _pointerInside = false;
                SyncMotion();
            },
            Children = new NodeList(),
        };
        stage.Attributes["data-slot"] = "onboarding-orbit-showcase";
        stage.Attributes["data-selected-agent"] = selected.Id;

        // Ambient pulsing aura + dashed inner ring + solid outer ring drawn crisply via DrawingSurface
        var paintBucket = reduceMotion ? 0 : (int)MathF.Floor(_elapsed * 30f);
        var ringsSurface = new DrawingSurface(_drawRings)
        {
            PaintVersion = paintBucket,
            AlwaysRepaint = !reduceMotion && !_pointerInside,
            ClipToBounds = true,
            Class = "octo-onb-orbit-canvas",
        };
        ringsSurface.Attributes["aria-hidden"] = "true";
        stage.Children.Add(ringsSurface);

        // Center luminous squircle with real Octopus mascot
        var centerDisc = new Div
        {
            Class = "octo-onb-orbit-center",
            Style = FormattableString.Invariant(
                $"left: {CenterX - 52.0:F1}px; top: {CenterY - 52.0 + centerBobY:F1}px;"),
            Children =
            {
                new AwBrandLogoIcon
                {
                    Alt = "Octopus",
                    Size = 78f,
                },
            },
        };
        centerDisc.Attributes["data-slot"] = "onboarding-orbit-center";
        stage.Children.Add(centerDisc);

        // 8 counter-rotating agent icon nodes
        for (var i = 0; i < Agents.Length; i++)
        {
            var agent = Agents[i];
            var radius = agent.Ring == 0 ? InnerRadius : OuterRadius;
            var speed = agent.Ring == 0 ? 0.14 : -0.095;
            var angle = agent.BaseAngle + elapsed * speed;
            var left = CenterX - (NodeSize / 2.0) + Math.Cos(angle) * radius;
            var top = CenterY - (NodeSize / 2.0) + Math.Sin(angle) * radius;
            var isSelected = string.Equals(agent.Id, selected.Id, StringComparison.Ordinal);
            var capturedId = agent.Id;

            var nodeBtn = new Div
            {
                Class = isSelected ? "octo-onb-orbit-node selected" : "octo-onb-orbit-node",
                Style = FormattableString.Invariant($"left: {left:F1}px; top: {top:F1}px;"),
                OnClick = _ => SelectAgent(capturedId),
                Children =
                {
                    new AgentIcon
                    {
                        AgentId = agent.Id,
                        AgentName = agent.Name,
                        Size = 20,
                    },
                },
            };
            nodeBtn.Attributes["data-slot"] = "onboarding-orbit-node";
            nodeBtn.Attributes["data-agent-id"] = agent.Id;
            nodeBtn.Attributes["title"] = agent.Name;
            stage.Children.Add(nodeBtn);
        }

        // Bottom frosted detail pill showing selected agent summary
        var pillChildren = new NodeList
        {
            new Text(selected.Name) { Class = "octo-onb-orbit-pill-name" },
        };
        if (selected.SupportsAcp)
        {
            pillChildren.Add(new Div
            {
                Class = "octo-onb-orbit-pill-acp",
                Children = { new Text("ACP") { Class = "octo-onb-orbit-pill-acp-text" } },
            });
        }

        pillChildren.Add(new Text(isZh ? selected.ZhDesc : selected.EnDesc)
        {
            Class = "octo-onb-orbit-pill-desc",
        });

        var detailPill = new Div
        {
            Class = "octo-onb-orbit-pill",
            Children = pillChildren,
        };
        detailPill.Attributes["data-slot"] = "onboarding-orbit-pill";
        stage.Children.Add(detailPill);

        return stage;
    }

    private void DrawRingsAndAura(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 4f || box.Height <= 4f)
        {
            return;
        }

        var dc = ctx.DrawingContext;
        var scaleX = box.Width / (float)StageWidth;
        var scaleY = box.Height / (float)StageHeight;
        var s = MathF.Min(scaleX, scaleY);
        var ox = box.X + (box.Width - (float)StageWidth * s) * 0.5f;
        var oy = box.Y + (box.Height - (float)StageHeight * s) * 0.5f;
        var cx = ox + (float)CenterX * s;
        var cy = oy + (float)CenterY * s;
        var center = new Point(cx, cy);
        var auraOpacity = _auraOpacity;

        // Smooth warm-coral to cool-blue pulsing radial aurora behind center mascot
        var outerAura = 142f * s;
        ReadOnlySpan<GradientStop> coralStops =
        [
            new GradientStop(0f, Color.FromRgba(0xFF, 0x7A, 0x38, (byte)Math.Clamp((int)MathF.Round(62f * auraOpacity), 10, 76))),
            new GradientStop(0.55f, Color.FromRgba(0xFF, 0x7A, 0x38, (byte)Math.Clamp((int)MathF.Round(24f * auraOpacity), 4, 38))),
            new GradientStop(1f, Color.FromRgba(0x6C, 0x93, 0xFF, 0)),
        ];
        dc.FillCircle(center, outerAura, new Paint(new RadialGradientBrush(center, outerAura, coralStops, SpreadMode.Pad, null)));

        // Inner dashed orbit ring (r = 98) — subtle crisp ring blending into aurora
        var innerR = (float)InnerRadius * s;
        var innerColor = Color.FromRgba(255, 255, 255, 26);
        var ringStroke = new Stroke(1.0f, StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);
        const int dashCount = 48;
        var stepAngle = (MathF.PI * 2f) / dashCount;
        for (var i = 0; i < dashCount; i++)
        {
            var a0 = i * stepAngle;
            var a1 = a0 + stepAngle * 0.48f;
            var p0 = new Point(cx + MathF.Cos(a0) * innerR, cy + MathF.Sin(a0) * innerR);
            var p1 = new Point(cx + MathF.Cos(a1) * innerR, cy + MathF.Sin(a1) * innerR);
            dc.DrawLine(p0, p1, innerColor, ringStroke);
        }

        // Outer subtle solid ring (r = 152) drawn as smooth 96-segment circle
        var outerR = (float)OuterRadius * s;
        var outerColor = Color.FromRgba(255, 255, 255, 14);
        const int segCount = 96;
        var segStep = (MathF.PI * 2f) / segCount;
        var prev = new Point(cx + outerR, cy);
        for (var i = 1; i <= segCount; i++)
        {
            var a = i * segStep;
            var next = new Point(cx + MathF.Cos(a) * outerR, cy + MathF.Sin(a) * outerR);
            dc.DrawLine(prev, next, outerColor, ringStroke);
            prev = next;
        }
    }
}
