using AwA.Arc;
using AwAUI.Svg;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Settings;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;

namespace Octopus.App.Settings;

/// <summary>
/// Resolves optional store/service parameters passed to Settings pages, falling back to <see cref="AwAppHost"/>
/// only when the host container has already been initialized (never bootstrapping disk stores in isolated unit tests).
/// </summary>
public static class AwSettingsServices
{
    public static T? Resolve<T>(T? explicitInstance) where T : class =>
        explicitInstance ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<T>() : null);
}

/// <summary>Marshals background async callbacks cleanly onto the AwAUI UI thread.</summary>
public static class AwSettingsUiThread
{
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (AwAppHost.IsInitialized
            && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher }
            && !dispatcher.CheckAccess())
        {
            dispatcher.Post(action);
            return;
        }

        action();
    }
}

/// <summary>
/// Localization helpers for AwAUI Settings views. Always prefers <see cref="AppLangResources.Get(AppLangResourceKind)"/>
/// and falls back to <see cref="AppLangResources.CurrentLanguage"/> bilingual copy for catalog items without a resource key.
/// </summary>
public static class AwSettingsText
{
    public static bool IsChinese =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(AppLangResourceKind key) => AppLangResources.Get(key);

    public static string Format(AppLangResourceKind key, params object?[] args) =>
        AppLangResources.Format(key, args);

    public static string Bi(string zh, string en) => IsChinese ? zh : en;

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unit]}";
    }
}

/// <summary>Device scope option shown in the Settings target-device switcher.</summary>
public sealed record AwSettingsDeviceOption(
    string Key,
    string Name,
    string Subtitle,
    string BadgeText,
    bool IsLocal,
    bool IsCloud,
    bool IsOnline,
    bool IsConnecting = false)
{
    public const string LocalKey = "local";

    public static string RemoteKey(string hostId) => $"remote:{hostId}";

    public BadgeVariant BadgeVariant => this switch
    {
        { IsLocal: true } => BadgeVariant.Secondary,
        { IsCloud: true, IsOnline: true } => BadgeVariant.Accent,
        { IsOnline: true } => BadgeVariant.Success,
        { IsConnecting: true } => BadgeVariant.Warning,
        _ => BadgeVariant.Outline,
    };

    public string AvatarClass => this switch
    {
        { IsCloud: true } => "octo-settings-device-avatar cloud",
        { IsLocal: true } => "octo-settings-device-avatar",
        _ => "octo-settings-device-avatar remote",
    };

    public string StatusDotClass => this switch
    {
        { IsOnline: true } => "octo-settings-device-status-dot online",
        { IsConnecting: true } => "octo-settings-device-status-dot connecting",
        _ => "octo-settings-device-status-dot",
    };
}

/// <summary>One navigation section entry in the Settings sidebar.</summary>
public sealed record AwSettingsNavItem(
    string Key,
    Func<string> TitleFactory,
    SvgDocument Icon,
    bool IsDeviceScoped,
    string Keywords)
{
    public string Title => TitleFactory();
}

/// <summary>One grouped navigation section in the Settings sidebar.</summary>
public sealed record AwSettingsNavGroup(
    string Header,
    bool IsDeviceScoped,
    IReadOnlyList<AwSettingsNavItem> Items);

/// <summary>One clickable search match returned by <see cref="AwSettingsSearchCatalog"/>.</summary>
public sealed record AwSettingsSearchResult(
    string SectionKey,
    string SectionTitle,
    string Title,
    string Description,
    SvgDocument Icon);

/// <summary>Bilingual search catalog covering all Settings Center pages and key options.</summary>
public static class AwSettingsSearchCatalog
{
    private sealed record IndexedEntry(
        string SectionKey,
        string TitleZh,
        string TitleEn,
        string DescZh,
        string DescEn,
        string Keywords);

    private static readonly IndexedEntry[] Entries =
    [
        // 1. General
        new("general", "语言与界面语言", "Language", "切换简体中文或英文界面", "Switch between Chinese and English UI", "language locale zh en i18n 语言 中文 英文"),
        new("general", "开机自启动与静默托盘", "Startup & Tray", "开机自动启动、静默最小化到托盘、关闭窗口行为与防止休眠", "Launch at login, start in tray, close window action, prevent sleep", "startup login autostart tray close sleep 托盘 自启动 关闭 休眠"),
        new("general", "启动恢复与断点续聊", "Startup Restore & Resume", "重启后恢复打开的项目、标签页及中断的智能体会话", "Restore projects, tabs, and interrupted agent turns on restart", "restore resume startup restart session 恢复 重启 会话"),
        new("general", "通知与提示音", "Notifications", "系统通知、任务完成提醒、审批等待通知与提示音", "OS notifications, task complete, approval waiting, sound", "notifications sound alert 通知 提示音"),
        new("general", "存储与图片缓存", "Storage & Image Cache", "查看与清理 Markdown / 远程图片磁盘缓存并设置上限", "Inspect and clear disk cache and adjust image cache cap", "cache storage clear limit mb disk 缓存 清理 上限 存储"),
        new("general", "配置备份与恢复", "Backup & Restore", "导出不含密钥的配置备份包，SHA-256 校验后合并或覆盖恢复", "Export non-secret backups and restore with Merge or Overwrite", "backup restore export import sha256 config 备份 恢复 导出 导入"),
        new("general", "团队配置与外部工具导入", "Team Config & External Import", "导出 .octopus/team.json 团队配置，或从 Orca / T3 Code 一键导入", "Export .octopus/team.json or import from Orca / T3 Code", "team.json orca t3 t3code import migrate 团队 配置 导入 迁移"),

        // 2. Appearance
        new("appearance", "主题与强调色", "Theme & Accent", "跟随系统 / 浅色 / 深色与 8 款强调色", "System, Light, Dark modes and 8 accent presets", "theme dark light accent color 主题 深色 浅色 强调色"),
        new("appearance", "字体、字号与界面密度", "Typography & Density", "紧凑 / 宽松布局密度、界面字体与字号滑块", "Compact/Comfortable density, UI font family and size", "font size density compact comfortable typography 字体 字号 紧凑 宽松"),
        new("appearance", "流式文字入场动效", "Streaming Text Reveal", "渐显、柔边、解码、像素拖尾等流式输出入场动画与粒度", "Fade, soft edge, decode, pixel trail streaming reveal animations", "stream reveal animation fade decode pixel trail blur rise 流式 动效 入场"),
        new("appearance", "工作台布局自定义", "Workbench Layout", "经典双栏、Codex 单栏树、专注模式与侧栏槽位开关", "Classic, Codex tree, Focus presets and sidebar slot toggles", "layout classic codex focus sidebar activity bar status bar 布局 双栏 单栏 边栏"),

        // 3. Agents
        new("agents", "默认打开方式 (GUI / 终端)", "Default Surface (GUI / CLI)", "为支持 ACP 的智能体选择图形界面或终端模式", "Choose ACP GUI or Terminal CLI as default open surface", "agent surface gui terminal acp 智能体 界面 终端"),
        new("agents", "默认权限、模型与扫描", "Default Permission, Model & Scan", "配置默认审批权限级别、全局默认模型与本机 CLI 重新扫描", "Configure default approval permission, model, and CLI rescan", "permission approval full auto model rescan 权限 审批 模型 扫描"),
        new("agents", "ACP 策略与多智能体协作", "ACP & Multi-Agent Collab", "ACP 适配器策略、表单/URL 授权、客户端文件/终端代理、建议提示与跨会话协作", "ACP adapter policy, elicitation, prompt suggestions, collab delegation", "acp adapter collab delegation proxy elicitation suggestions 协作 派活 代理 适配器"),
        new("agents", "ACP 注册表发现与一键安装", "ACP Registry & One-Click Install", "浏览官方 ACP 注册表、一键安装 CLI 与自定义智能体、管理多账户", "Browse ACP Registry, one-click install CLIs, custom agents, and multi-accounts", "acp registry install custom agent account envdir keyring 注册表 安装 自定义 多账户"),

        // 4. Providers
        new("providers", "模型提供商与 API 密钥", "Model Providers & API Keys", "管理 Anthropic / OpenAI / Gemini 兼容中转站、拉取模型、分享深链与密钥", "Manage Anthropic, OpenAI, Gemini providers, fetch models, share links, and secrets", "provider api key openrouter deepseek anthropic openai gemini fetch models share link 提供商 密钥 模型"),
        new("providers", "CoWork 模型额度与同步", "CoWork Model Quota & Sync", "查看 CoWork 绑定状态、实时余额、切换团队并同步托管模型", "View CoWork binding, balance, switch team, and sync managed models", "cowork sync models team quota balance 团队 配额 余额 同步"),

        // 5. MCP
        new("mcp", "MCP 服务与内置协作总线", "MCP Servers & Collab Bus", "配置 stdio / HTTP / SSE MCP 工具、一键模板、连接测试、工具调试与智能体分配", "Configure stdio/HTTP/SSE MCP servers, live probe, tool debugger, and agent assignment", "mcp stdio sse http tools collab probe debug assign filesystem playwright 服务 调试 工具"),

        // 6. Skills & Memory
        new("skills", "技能库与 SKILL.md 编辑器", "Skills Library & SKILL.md Editor", "新建、编辑、预览、删除或从目录 / ZIP / URL 导入 SKILL.md 技能包", "Create, edit, preview, delete, or import SKILL.md from folder, ZIP, or URL", "skill skill.md import zip url delete preview 技能 导入 预览 删除"),
        new("skills", "项目记忆与同步路径", "Project Memory & Sync Locations", "管理 AGENTS.md / CLAUDE.md / MEMORY.md 记忆与跨智能体自定义目录", "Manage AGENTS.md, CLAUDE.md, MEMORY.md and cross-agent sync locations", "memory agents.md claude.md locations sync custom 记忆 路径 同步"),

        // 7. Budget
        new("budget", "用量预算与熔断", "Usage Budget & Breaker", "配置日/周/月 USD 上限、按智能体/项目限额、降级模型与超限保护", "Daily/weekly/monthly USD caps, per-agent/project limits, fallback model", "budget spend limit usd circuit breaker token spike fallback 预算 熔断 上限 降级"),

        // 8. Workspace Cleanup
        new("workspace-cleanup", "工作区目录与自动清理", "Workspaces & Auto Cleanup", "设置 Git Worktree 根目录、立即清理、手动检查与已合并/未修改/不活跃规则", "Configure worktree root, run cleanup now, inspect, and auto-cleanup rules", "workspace worktree git cleanup branch merged inactive run now 工作区 清理 分支"),

        // 9. Sandboxes
        new("sandboxes", "容器运行时与沙盒档案", "Container Runtimes & Sandbox Profiles", "检测 Docker / Podman / Apple Container，配置镜像、CPU/内存限制与网络策略", "Detect Docker/Podman/Apple Container and configure image, resource, and network policies", "sandbox docker podman apple opensandbox container image network memory cpu 沙盒 容器 镜像 网络"),

        // 10. Terminal
        new("terminal", "终端 Shell、字体与回看行数", "Terminal Shell, Font & Scrollback", "设置默认 Shell、等宽字体、字号、行高、回看行数与多行粘贴确认", "Configure shell, monospace font, size, line height, scrollback, and paste confirmation", "terminal shell zsh bash pwsh font size line height scrollback paste 终端 字体 字号 行高 回看"),
        new("terminal", "终端配色主题、内联图片与 Shell 集成", "Terminal Themes, Inline Images & Shell Integration", "切换内置或插件终端配色方案、Kitty/iTerm2 内联图片与 OSC 133 命令块", "Choose built-in or plugin terminal themes, inline images, and OSC 133 command blocks", "terminal theme palette color inline image kitty osc133 shell integration 终端 配色 主题 内联图片 集成"),

        // 11. SSH
        new("ssh", "SSH 主机配置与连通性测试", "SSH Hosts & Connection Test", "读取与管理 ~/.ssh/config 主机、端口、私钥、ProxyJump 跳板机与测试连接", "Manage ~/.ssh/config hosts, ports, identity files, ProxyJump, and test connections", "ssh config host alias port key proxyjump mosh telnet test 主机 密钥 跳板机 测试"),

        // 12. Remote Access (Host & Sharing)
        new("remote", "宿主局域网访问与中继配置", "Host LAN Access & Relay", "配置设备名称、局域网端口、中继服务器地址与 Access Key", "Configure device name, LAN port, relay server URL, and Access Key", "remote host lan port relay url access key sharing 远程 宿主 局域网 端口 中继"),
        new("remote", "二维码配对、SAS 安全码与设备撤销", "QR Pairing, SAS Verification & Revoke", "开启配对二维码、核对 6 位 SAS 安全码批准/拒绝连接或撤销已配对设备", "Open pairing QR code, approve/refuse 6-digit SAS requests, and revoke paired devices", "pair pairing qr sas allow refuse revoke device 配对 二维码 安全码 批准 拒绝 撤销"),

        // 13. Account & Devices
        new("account-devices", "账号登录、访问密码与跨设备连接", "Account, Access Password & Device Connect", "管理本机 8 位访问密码、恢复锁定、查看账号下所有设备并通过密码直连", "Manage 8-char access password, resume lockout, list account devices, and connect", "account devices password access suspend resume connect 账号 设备 访问密码 锁定 恢复 连接"),
        new("account-devices", "Octopus Cloud 云主机管理", "Octopus Cloud Machine Lifecycle", "开通、唤醒、休眠、更新、重置或删除 Octopus Cloud 云主机及自动启动策略", "Provision, start/wake, stop/hibernate, update, reset, or delete Octopus Cloud machines", "cloud machine provision start wake stop hibernate reset delete auto start 云主机 云电脑 开通 唤醒 休眠"),

        // 14. Remote Hosts
        new("remote-hosts", "远程主机配对与管理", "Remote Hosts Pairing & Management", "通过地址或配对链接连接其他 Octopus 桌面或服务器主机并远程配置", "Pair and connect to other Octopus desktop or server hosts and configure remotely", "remote hosts pair connect disconnect configure 远程主机 远端主机 配对 连接"),

        // 15. Shortcuts
        new("shortcuts", "键盘快捷键与发送键位", "Keyboard Shortcuts & Send Key", "查看导航、标签页、终端与代码编辑器快捷键，自定义发送消息快捷键", "View navigation, tab, terminal, and editor keybindings and composer send shortcut", "shortcuts keybindings hotkey keyboard send enter cmd ctrl 快捷键 热键 键盘"),

        // 16. Wallet
        new("wallet", "CoWork 钱包余额与快捷充值", "CoWork Wallet & Direct Recharge", "查看现金/赠送/冻结余额、切换计费团队、选择币种与金额充值并轮询订单", "View balance breakdown, switch billing team, pick currency/amount, and poll orders", "wallet balance recharge topup stripe currency team order 钱包 余额 充值 币种 订单"),

        // 17. Experiments
        new("experiments", "实验性编辑器、差异对比与行内补全", "Experimental Code Editor, Diff & Inline AI", "开启 Monaco 代码编辑器、Git 差异视图、LSP 语言服务与行内 AI 补全", "Toggle Code Editor, Diff Editor, LSP integration, and inline AI completion", "experiments code editor diff inline completion autocomplete debounce 实验 编辑器 差异 补全"),
        new("experiments", "LSP 语言服务器检测与一键安装", "LSP Language Servers & One-Click Install", "扫描 PATH 中的语言服务器并一键安装 csharp-ls、tsserver、pyright、gopls 等", "Detect language servers on PATH and one-click install csharp-ls, pyright, gopls, etc.", "lsp language server install csharp typescript pyright rust gopls clangd 语言服务器 安装"),

        // 18. About
        new("about", "版本信息、软件更新与更新频道", "Version, Software Updates & Channel", "检查更新、下载并重启安装、跳过版本、切换正式/预览版频道与延迟天数", "Check for updates, download and restart, skip release, switch Stable/Preview channel", "about version update download restart skip channel stable preview defer 关于 版本 更新 下载 频道"),
        new("about", "数据目录、日志目录与诊断信息", "Data Directories & Diagnostics", "打开数据/日志/缓存目录，一键复制系统与运行时诊断报告", "Open data, logs, and cache directories or copy system diagnostics", "data logs cache directory diagnostics copy github changelog 数据 日志 诊断"),

        // 19. Plugins
        new("plugins", "插件管理、权限与插件市场", "Plugins, Permissions & Marketplace", "启用/停用/重载/卸载插件、管理权限授权、浏览插件市场与插件主题", "Enable, reload, uninstall plugins, manage permissions, browse marketplace and themes", "plugins marketplace permissions grants theme install uninstall 插件 市场 权限 主题"),

        // 20. Voice
        new("voice", "语音输入与本地转写", "Voice Input & Local Dictation", "配置麦克风听写、Whisper 模型、触发快捷键与语音转写语言", "Configure microphone dictation, Whisper model, hotkey, and speech language", "voice dictation whisper microphone stt speech audio 语音 听写 麦克风 转写"),
    ];

    public static IReadOnlyList<AwSettingsSearchResult> Search(
        string? query,
        IReadOnlyList<AwSettingsNavItem> sections)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var needle = query.Trim();
        var sectionLookup = sections.ToDictionary(static s => s.Key, StringComparer.Ordinal);
        var results = new List<AwSettingsSearchResult>();
        var seenSections = new HashSet<string>(StringComparer.Ordinal);

        // 1. Direct section matches first
        foreach (var section in sections)
        {
            var title = section.Title;
            if (title.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new AwSettingsSearchResult(
                    section.Key,
                    title,
                    title,
                    "",
                    section.Icon));
                seenSections.Add(section.Key);
            }
        }

        // 2. Specific setting-item matches
        foreach (var entry in Entries)
        {
            if (!sectionLookup.TryGetValue(entry.SectionKey, out var sec))
            {
                continue;
            }

            if (entry.TitleZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.TitleEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.DescZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.DescEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                var itemTitle = AwSettingsText.Bi(entry.TitleZh, entry.TitleEn);
                var itemDesc = AwSettingsText.Bi(entry.DescZh, entry.DescEn);
                // Avoid duplicate exact title when section itself already matched with identical label
                if (seenSections.Contains(entry.SectionKey) && string.Equals(itemTitle, sec.Title, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new AwSettingsSearchResult(
                    sec.Key,
                    sec.Title,
                    itemTitle,
                    itemDesc,
                    sec.Icon));
            }
        }

        return results;
    }
}

/// <summary>
/// Maps Octopus streaming text reveal settings (<see cref="StreamRevealEffectValues"/> and
/// <see cref="StreamRevealUnitValues"/>) to AwAUI <see cref="StreamRevealOptions"/> and
/// <see cref="StreamPacerOptions"/> for the Appearance three-sentence lighthouse live preview.
/// </summary>
public static class AwStreamRevealHelper
{
    public static MarkdownServices CreatePreviewServices() => new()
    {
        Plugins = [new MarkdownHighlightPlugin()],
        ContextMenu = false,
    };

    public static StreamRevealUnit ParseUnit(string? unitKey) => StreamRevealUnitValues.Normalize(unitKey) switch
    {
        StreamRevealUnitValues.Word => StreamRevealUnit.Word,
        StreamRevealUnitValues.Phrase => StreamRevealUnit.Phrase,
        _ => StreamRevealUnit.Letter,
    };

    public static StreamRevealOptions ResolveRevealOptions(string? effectKey, string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamRevealEffectValues.Normalize(effectKey) switch
        {
            StreamRevealEffectValues.None => StreamRevealOptions.None,
            StreamRevealEffectValues.SoftEdge => StreamRevealOptions.SoftEdge(unit: unit),
            StreamRevealEffectValues.Decode => StreamRevealOptions.Decode(unit: unit),
            StreamRevealEffectValues.PixelTrail => StreamRevealOptions.PixelTrail(unit: unit),
            StreamRevealEffectValues.BlurIn => StreamRevealOptions.BlurIn(unit: unit),
            StreamRevealEffectValues.Rise => StreamRevealOptions.Rise(unit: unit),
            _ => StreamRevealOptions.DefaultFade with { Unit = unit },
        };
    }

    public static StreamPacerOptions ResolvePacerOptions(string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamPacerOptions.Default with { Unit = unit };
    }

    public static MarkdownStream CreatePreviewStream(
        MarkdownServices services,
        string? effectKey,
        string? unitKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        var pacing = ResolvePacerOptions(unitKey);
        var reveal = ResolveRevealOptions(effectKey, unitKey);
        var stream = services.CreateStream(pacing, smooth: true);
        stream.RevealOptions = reveal;
        stream.ShowCaret = false;
        return stream;
    }

    public static string ResolveDescription(string? effectKey) => StreamRevealEffectValues.Normalize(effectKey) switch
    {
        StreamRevealEffectValues.None => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectNoneDesc),
        StreamRevealEffectValues.SoftEdge => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectSoftEdgeDesc),
        StreamRevealEffectValues.Decode => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectDecodeDesc),
        StreamRevealEffectValues.PixelTrail => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectPixelTrailDesc),
        StreamRevealEffectValues.BlurIn => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectBlurInDesc),
        StreamRevealEffectValues.Rise => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectRiseDesc),
        _ => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectFadeDesc),
    };
}
