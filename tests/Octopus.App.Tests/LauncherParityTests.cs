using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentLauncher;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LauncherParityTests
{
    [Fact]
    public void LaunchPanel_switching_agents_updates_models_and_efforts_from_catalog()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
        };

        using var handle = session.MountNode(panel, new Size(460, 620));

        var claudeTexts = CollectTexts(handle.Root.RootElement);
        var claudeModelIds = CollectModelIds(handle.Root.RootElement);
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Claude Sonnet 4.5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "GPT-5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Gemini 2.5 Pro", StringComparison.Ordinal));

        var claudeModels = catalog.Find("claude")?.Capabilities.Model?.Options;
        Assert.NotNull(claudeModels);
        Assert.NotEmpty(claudeModels!);
        Assert.Contains(claudeModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(claudeTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));

        // Switch agent to Codex CLI — models must dynamically change to Codex models, not stay stuck on Claude.
        panel.SelectedAgentId = "codex";
        panel.SelectedAgentName = "Codex CLI";
        session.PumpFrames(2);

        var codexTexts = CollectTexts(handle.Root.RootElement);
        var codexModelIds = CollectModelIds(handle.Root.RootElement);
        var codexModels = catalog.Find("codex")?.Capabilities.Model?.Options;
        Assert.NotNull(codexModels);
        Assert.NotEmpty(codexModels!);
        Assert.Contains(codexModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(codexTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(codexModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));

        // Switch agent to Antigravity CLI — models must update again to Antigravity catalog models.
        panel.SelectedAgentId = "agy";
        panel.SelectedAgentName = "Antigravity CLI";
        session.PumpFrames(2);

        var agyTexts = CollectTexts(handle.Root.RootElement);
        var agyModelIds = CollectModelIds(handle.Root.RootElement);
        var agyModels = catalog.Find("agy")?.Capabilities.Model?.Options;
        Assert.NotNull(agyModels);
        Assert.NotEmpty(agyModels!);
        Assert.Contains(agyModelIds, id => string.Equals(id, agyModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(agyTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(agyModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LaunchPanel_emits_launch_spec_for_selected_agent()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "codex",
            SelectedAgentName = "Codex CLI",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = spec => emitted = spec,
        };

        using var handle = session.MountNode(panel, new Size(460, 640));

        // Pick an explicit Codex catalog model row before launching.
        var modelRow = FindFirstNonEmptyModelRow(handle.Root.RootElement);
        Assert.NotNull(modelRow);
        var expectedModelId = modelRow!.GetAttribute("data-model-id");
        Assert.False(string.IsNullOrWhiteSpace(expectedModelId));
        ClickElement(handle, modelRow);

        var launchBtn = FindLaunchGuiButton(handle.Root.RootElement);
        Assert.NotNull(launchBtn);
        ClickElement(handle, launchBtn!);

        Assert.NotNull(emitted);
        Assert.Equal("codex", emitted!.AgentId);
        Assert.Equal(AgentSurface.Gui, emitted.Surface);
        Assert.Equal(expectedModelId, emitted.ModelId);
    }

    [Fact]
    public void LaunchPanel_renders_provider_tag_filter_chips_and_filters_models_on_click()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var providerStore = new StubProviderStore(
            new ModelProviderRecord
            {
                Id = "openrouter-agg",
                Name = "OpenRouter",
                Protocol = ProviderProtocol.Anthropic,
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "anthropic/claude-sonnet-4", DisplayName = "Claude Sonnet 4", Enabled = true },
                    new ManagedModelSpec { Id = "openai/gpt-5", DisplayName = "GPT-5", Enabled = true },
                    new ManagedModelSpec { Id = "google/gemini-2.5-pro", DisplayName = "Gemini 2.5 Pro", Enabled = true },
                ],
            });

        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            ProviderStore = providerStore,
            SettingsStore = session.Settings,
        };

        using var handle = session.MountNode(panel, new Size(460, 720));

        // Switch backend to the multi-vendor managed provider.
        panel.SelectBackend(AgentBackendRefs.Provider("openrouter-agg"));
        session.PumpFrames(2);

        Assert.True(panel.HasModelProviderTags);
        var chips = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-tag-chip");
        Assert.True(chips.Count >= 4, $"Expected All + 3 vendor chips, got {chips.Count}.");

        // Grouped headers should render when All is active.
        var headers = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-model-group-header");
        Assert.NotEmpty(headers);

        // Click the OpenAI tag chip and verify only OpenAI models remain visible.
        var openAiChip = chips.FirstOrDefault(c => string.Equals(c.GetAttribute("data-tag"), "OpenAI", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(openAiChip);
        ClickElement(handle, openAiChip!);

        var filteredModelIds = CollectModelIds(handle.Root.RootElement);
        Assert.Contains("openai/gpt-5", filteredModelIds, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("anthropic/claude-sonnet-4", filteredModelIds, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("google/gemini-2.5-pro", filteredModelIds, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void LaunchPanel_uses_localized_default_backend_and_permission_labels()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var originalLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var panel = new AwAgentLaunchPanel
            {
                SelectedAgentId = "claude",
                SelectedAgentName = "Claude Code",
                AgentCatalog = catalog,
                SettingsStore = session.Settings,
            };

            using var handle = session.MountNode(panel, new Size(460, 660));
            var texts = CollectTexts(handle.Root.RootElement);

            // Never show raw unlocalized strings "Default Subscription Account" or "Ask".
            Assert.DoesNotContain(texts, static t => t.Contains("Default Subscription Account", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, static t => string.Equals(t, "Ask", StringComparison.Ordinal));
            Assert.DoesNotContain(panel.CurrentBackendOptions, static o => o.Label.Contains("Default Subscription Account", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(panel.CurrentPermissionOptions, static o => string.Equals(o.Label, "Ask", StringComparison.Ordinal));

            var expectedDefaultAccount = AppLangResources.Get(AppLangResourceKind.AccountDefaultName);
            var expectedDefaultPerm = AppLangResources.Get(AppLangResourceKind.PermissionDefault);
            Assert.Contains(panel.CurrentBackendOptions, o => string.Equals(o.Label, expectedDefaultAccount, StringComparison.Ordinal));
            Assert.Equal(expectedDefaultPerm, panel.CurrentSelectedPermissionLabel);
            Assert.Contains(texts, t => t.Contains(expectedDefaultPerm, StringComparison.Ordinal));
        }
        finally
        {
            AppLangResources.TrySetLanguage(originalLang);
        }
    }

    [Fact]
    public void LaunchPanel_renders_collapsible_mcp_drawer_and_emits_enabled_mcp_server_ids()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var mcpServers = new List<McpServerRecord>
        {
            new()
            {
                Id = "mcp-fs",
                Name = "filesystem",
                Transport = McpTransportKinds.Stdio,
                Command = "npx",
                Args = ["-y", "@modelcontextprotocol/server-filesystem", "."],
                Enabled = true,
            },
            new()
            {
                Id = "mcp-docs",
                Name = "company-docs",
                Transport = McpTransportKinds.Http,
                Url = "https://mcp.example.com/docs",
                Enabled = false,
            },
        };

        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            AvailableMcpServers = mcpServers,
            OnLaunchSpecRequested = spec => emitted = spec,
        };

        using var handle = session.MountNode(panel, new Size(460, 760));

        Assert.True(panel.HasMcpOptions);
        var trigger = FindByAttr(handle.Root.RootElement, "data-slot", "launcher-mcp-trigger");
        Assert.NotNull(trigger);
        Assert.False(panel.IsMcpDrawerExpanded);

        // Expand the collapsible MCP drawer via click.
        ClickElement(handle, trigger!);
        Assert.True(panel.IsMcpDrawerExpanded);
        session.PumpFrames(4);

        var mcpRows = FindAllByAttr(handle.Root.RootElement, "data-slot", "launcher-mcp-row");
        Assert.Equal(2, mcpRows.Count);

        // Enable the initially-disabled HTTP server for this session.
        var docsRow = mcpRows.FirstOrDefault(r => string.Equals(r.GetAttribute("data-mcp-id"), "mcp-docs", StringComparison.Ordinal));
        Assert.NotNull(docsRow);
        panel.SetMcpChoice("company-docs", isSelected: true);
        session.PumpFrames(2);

        var launchBtn = FindLaunchGuiButton(handle.Root.RootElement);
        Assert.NotNull(launchBtn);
        ClickElement(handle, launchBtn!);

        Assert.NotNull(emitted);
        Assert.NotNull(emitted!.EnabledMcpServerIds);
        Assert.Contains("mcp-fs", emitted.EnabledMcpServerIds!, StringComparer.Ordinal);
        Assert.Contains("mcp-docs", emitted.EnabledMcpServerIds!, StringComparer.Ordinal);
    }

    [Fact]
    public void LauncherMenuView_invokes_OnExpandedChanged_when_expanding_and_collapsing_sub_panel()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var events = new List<bool>();

        var menu = new AwLauncherMenuView
        {
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OnExpandedChanged = expanded => events.Add(expanded),
        };

        using var handle = session.MountNode(menu, new Size(640, 620));

        // Expand the first agent via its chevron button.
        var expandChevron = FindByAttr(handle.Root.RootElement, "data-action", "launcher-expand-agent");
        Assert.NotNull(expandChevron);
        ClickElement(handle, expandChevron!);

        Assert.NotEmpty(menu.CurrentExpandedAgentId);
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel"));
        Assert.Equal([true], events);

        // Clicking the same chevron again collapses the sub-panel and fires OnExpandedChanged(false).
        expandChevron = FindByAttr(handle.Root.RootElement, "data-action", "launcher-expand-agent");
        Assert.NotNull(expandChevron);
        ClickElement(handle, expandChevron!);

        Assert.Equal(string.Empty, menu.CurrentExpandedAgentId);
        Assert.Null(FindByAttr(handle.Root.RootElement, "data-slot", "launcher-sub-panel"));
        Assert.Equal([true, false], events);
    }

    private sealed class StubProviderStore : IProviderStore
    {
        public StubProviderStore(params ModelProviderRecord[] providers)
        {
            Current = new ProvidersDocument { Providers = [.. providers] };
        }

        public ProvidersDocument Current { get; }

        public event EventHandler? Changed;

        public void Load()
        {
        }

        public void Update(Action<ProvidersDocument> mutate)
        {
            mutate(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static Element? FindFirstNonEmptyModelRow(Element root)
    {
        if (string.Equals(root.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(root.GetAttribute("data-model-id")))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstNonEmptyModelRow(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static Element? FindLaunchGuiButton(Element root)
    {
        if (FindByAttr(root, "data-action", "launch-gui") is { } direct)
        {
            return direct;
        }

        var footer = FindByAttr(root, "data-slot", "launcher-footer");
        if (footer is null)
        {
            return null;
        }

        var expectedLabel = AppLangResources.Get(AppLangResourceKind.LaunchGui);
        return FindElementContainingText(footer, expectedLabel);
    }

    private static Element? FindElementContainingText(Element root, string text)
    {
        if (string.Equals(root.TextContent?.Trim(), text, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindElementContainingText(child, text) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<string> CollectTexts(Element root)
    {
        var list = new List<string>();
        WalkTexts(root, list);
        return list;
    }

    private static void WalkTexts(Element el, List<string> texts)
    {
        if (el.IsTextNode && !string.IsNullOrWhiteSpace(el.TextContent))
        {
            texts.Add(el.TextContent.Trim());
        }

        foreach (var child in el.Children)
        {
            WalkTexts(child, texts);
        }
    }

    private static List<string> CollectModelIds(Element root)
    {
        var list = new List<string>();
        WalkModelIds(root, list);
        return list;
    }

    private static void WalkModelIds(Element el, List<string> modelIds)
    {
        if (string.Equals(el.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && el.GetAttribute("data-model-id") is { Length: > 0 } modelId)
        {
            modelIds.Add(modelId);
        }

        foreach (var child in el.Children)
        {
            WalkModelIds(child, modelIds);
        }
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string name, string value)
    {
        var list = new List<Element>();
        WalkAttr(root, name, value, list);
        return list;
    }

    private static void WalkAttr(Element el, string name, string value, List<Element> results)
    {
        if (string.Equals(el.GetAttribute(name), value, StringComparison.Ordinal))
        {
            results.Add(el);
        }

        foreach (var child in el.Children)
        {
            WalkAttr(child, name, value, results);
        }
    }
}
