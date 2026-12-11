using CommunityToolkit.Mvvm.Input;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Settings;

/// <summary>One statically registered searchable item in the settings index (section overview or individual option).</summary>
public sealed record SettingsSearchEntry(
    string Id,
    string SectionKey,
    string SectionTitleZh,
    string SectionTitleEn,
    string TitleZh,
    string TitleEn,
    string DescriptionZh,
    string DescriptionEn,
    string Keywords,
    bool IsSectionOverview,
    params string[] MatchHints);

/// <summary>A localized search result shown in the settings sidebar and navigated to on activation.</summary>
public sealed class SettingsSearchResult
{
    public required string Id { get; init; }
    public required string SectionKey { get; init; }
    public required LucideIconKind SectionIcon { get; init; }
    public required string SectionTitle { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required bool IsSectionOverview { get; init; }
    public required IReadOnlyList<string> MatchHints { get; init; }
    public required int Score { get; init; }
    public required IRelayCommand SelectCommand { get; init; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

/// <summary>
/// Lightweight, NativeAOT-safe bilingual search index covering all settings sections and their individual options.
/// Searches across Chinese and English titles, descriptions, section names, and technical keywords.
/// </summary>
public static class SettingsSearchCatalog
{
    public static IReadOnlyList<SettingsSearchEntry> Entries { get; } =
    [
        // =====================================================================
        // 1. Agents (agents)
        // =====================================================================
        Section("agents", "智能体", "Agents",
            "管理已安装智能体、默认打开方式、权限、ACP 适配器、跨会话协作与代理。",
            "Manage installed agents, default surface, permissions, ACP adapters, collaboration, and proxy.",
            "agent cli acp claude codex cursor opencode gemini 智能体 代理"),
        Option("agents.surface", "agents", "智能体", "Agents",
            "默认打开方式 (GUI / 终端 CLI)", "Default Launch Surface (GUI / Terminal CLI)",
            "选择新建智能体会话时默认使用图形界面 (ACP) 还是终端命令行 (CLI)。",
            "Choose whether new agent sessions open in GUI (ACP) or Terminal (CLI) by default.",
            "gui acp terminal cli surface mode 默认 打开方式 图形界面 终端 命令行",
            "Default open mode", "默认打开方式", "GUI (ACP)", "Terminal (CLI)", "终端 (CLI)"),
        Option("agents.default-permission", "agents", "智能体", "Agents",
            "默认权限模式", "Default Permission",
            "未单独设置权限的智能体默认使用的审批级别（询问、自动接受编辑、自动批准、完全访问）。",
            "Approval level used by agents without a custom permission (Ask, Accept edits, Auto-approve, Full access).",
            "permission approval ask auto accept edits full access bypass 权限 审批 自动批准 完全访问",
            "Default permission", "默认权限"),
        Option("agents.acp-adapter", "agents", "智能体", "Agents",
            "ACP 适配器策略", "ACP Adapter Policy",
            "控制 ACP 协议适配器如何调度、兼容与连接外部智能体进程。",
            "Controls how ACP adapters schedule and connect external agent processes.",
            "acp adapter policy 适配器 策略",
            "ACP adapter policy", "ACP 适配器策略"),
        Option("agents.acp-elicitation", "agents", "智能体", "Agents",
            "ACP 表单与 URL 授权请求", "ACP Form & URL Elicitation",
            "允许智能体在运行过程中通过结构化表单或外部 URL 向你请求确认或授权。",
            "Allow agents to request structured form input or URL authorization during a run.",
            "acp form url elicitation oauth auth 表单 授权 请求",
            "Form elicitation", "URL elicitation", "表单请求", "URL 请求"),
        Option("agents.acp-client-caps", "agents", "智能体", "Agents",
            "ACP 客户端文件系统与终端代理", "ACP Client File System & Terminal",
            "允许 ACP 智能体通过 Octopus 客户端读写工作区文件或托管运行终端命令。",
            "Allow ACP agents to access workspace files or run terminal commands via Octopus.",
            "acp client filesystem terminal read write exec 文件系统 终端",
            "Client file system", "Client terminal", "客户端文件系统", "客户端终端"),
        Option("agents.acp-prompt-suggestions", "agents", "智能体", "Agents",
            "建议提示词（Tab 补全）", "Prompt Suggestions (Tab Accept)",
            "在聊天输入框中直接显示 Claude Code、Codex 等原生后续建议提示，按或单击 Tab 即可填入。",
            "Show native follow-up prompt suggestions from Claude Code, Codex, and other ACP agents in the chat input; press or click Tab to accept.",
            "acp prompt suggestions followup tab ghost claude codex 建议提示 提示词 后续建议 补全",
            "Prompt suggestions", "建议提示词"),
        Option("agents.collab", "agents", "智能体", "Agents",
            "跨会话协作 (Collab Bus)", "Cross-Session Collaboration",
            "启用多智能体协同、默认工作区隔离模式（共享 / Worktree / 只读）、终端桥接与最大跳转轮数。",
            "Enable multi-agent collaboration, default isolation (shared, worktree, read-only), terminal bridge, and max hops.",
            "collab delegation subagent swarm isolation worktree read_only max hops remote hosts 协作 委派 隔离 跳转",
            "Cross-session collaboration", "Default isolation", "Terminal bridge", "Max hops", "跨会话协作", "默认隔离"),
        Option("agents.system-proxy", "agents", "智能体", "Agents",
            "使用系统代理", "Use the System Proxy",
            "让在这里启动的智能体和终端走系统代理（保留已有 HTTP_PROXY / HTTPS_PROXY / ALL_PROXY）。",
            "Route agents and terminals through the system proxy while preserving existing HTTP_PROXY/HTTPS_PROXY/ALL_PROXY.",
            "proxy http_proxy https_proxy all_proxy network vpn 代理 网络",
            "Use the system proxy", "使用系统代理"),
        Option("agents.per-agent", "agents", "智能体", "Agents",
            "单个智能体配置（命令 / 模型 / 环境变量 / 多账号）", "Per-Agent Config (Command / Model / Env / Accounts)",
            "为每个已安装智能体配置命令路径、默认模型、思考强度、快速模式、附加参数、环境变量与多账号，或添加自定义智能体。",
            "Configure command, model, effort, fast mode, extra args, environment variables, and accounts per agent, or add custom agents.",
            "model effort fast extra args env api key account custom agent claude codex cursor opencode 模型 环境变量 账号 自定义智能体",
            "Installed", "已安装", "Add agent", "添加智能体"),

        // =====================================================================
        // 2. Model Providers (providers)
        // =====================================================================
        Section("providers", "模型提供商", "Model Providers",
            "配置 OpenAI、Anthropic、DeepSeek、自定义 API 中转站、Base URL 与 CoWork 绑定模型。",
            "Configure OpenAI, Anthropic, DeepSeek, custom API endpoints, Base URL, and CoWork bound models.",
            "provider api key base url openai anthropic deepseek gemini ollama cowork 模型 提供商 接口 密钥"),
        Option("providers.add", "providers", "模型提供商", "Model Providers",
            "添加模型提供商与 API 密钥", "Add Model Provider & API Key",
            "从模板库或自定义表单添加兼容 OpenAI / Anthropic / Gemini 协议的模型提供商、Base URL 与默认模型。",
            "Add OpenAI, Anthropic, or Gemini compatible providers with custom Base URL, API key, and model mappings.",
            "add provider wizard template base url api key protocol openai anthropic deepseek openrouter 添加 提供商 中转 密钥",
            "Model Providers", "模型提供商", "Add provider", "添加提供商"),
        Option("providers.cowork", "providers", "模型提供商", "Model Providers",
            "CoWork 绑定模型与配额同步", "CoWork Bound Model Quota & Sync",
            "查看与同步 CoWork 账号及团队绑定的模型配额列表。",
            "Inspect and sync model quotas bound to your CoWork account and teams.",
            "cowork sync models team quota 团队 配额 同步",
            "Sync Models", "CoWork"),

        // =====================================================================
        // 2b. Wallet (wallet)
        // =====================================================================
        Section("wallet", "钱包", "Wallet",
            "查看已登录设备的 CoWork 账户余额，切换计费团队并通过 Stripe 直接充值。",
            "View your CoWork wallet balance on signed-in devices, switch billing team, and top up via Stripe.",
            "wallet balance recharge topup top up stripe cowork payment billing 钱包 余额 充值 支付 团队"),
        Option("wallet.recharge", "wallet", "钱包", "Wallet",
            "CoWork 余额充值", "CoWork Balance Top Up",
            "选择充值金额与支付币种，直接跳转 Stripe 支付并自动刷新余额。",
            "Select an amount and currency to pay with Stripe Checkout and refresh your balance automatically.",
            "wallet recharge top up stripe usd hkd cny balance 充值 余额 钱包 支付",
            "Wallet", "钱包", "Top Up", "立即充值"),

        // =====================================================================
        // 3. MCP Servers (mcp)
        // =====================================================================
        Section("mcp", "MCP 服务", "MCP Servers",
            "管理 Model Context Protocol (MCP) 工具服务、内置 Collab Bus 与连接器预设。",
            "Manage Model Context Protocol (MCP) servers, built-in Collab Bus, and connector presets.",
            "mcp model context protocol stdio http sse tool server 工具 服务 连接器"),
        Option("mcp.collab-bus", "mcp", "MCP 服务", "MCP Servers",
            "内置 Octopus Collab Bus MCP", "Built-in Octopus Collab Bus MCP",
            "开启或关闭内置多智能体协作总线 MCP 工具（list_peers、delegate_task、send_message 等）。",
            "Toggle the built-in multi-agent collaboration bus MCP server (list_peers, delegate_task, send_message).",
            "mcp collab bus delegate_task send_message 内置 协作 总线",
            "Collab Bus", "Octopus Collab"),
        Option("mcp.servers", "mcp", "MCP 服务", "MCP Servers",
            "添加与调试 MCP 服务 (stdio / HTTP)", "Add & Debug MCP Servers (stdio / HTTP)",
            "通过模板或自定义表单添加 stdio / HTTP MCP 服务，配置环境变量、作用域与智能体分配并测试调用工具。",
            "Register stdio or HTTP MCP servers from templates or custom config, assign agents, and test tools.",
            "mcp stdio http sse endpoint url command args env headers scope project global debugger 工具 调试",
            "MCP Servers", "MCP 服务"),

        // =====================================================================
        // 4. Skills & Memory (skills)
        // =====================================================================
        Section("skills", "技能与记忆", "Skills & Memory",
            "统一管理跨智能体技能库 (SKILL.md) 与三级继承项目共享记忆。",
            "Manage unified cross-agent Skill library (SKILL.md) and 3-tier shared project memory.",
            "skills memory skill.md agents.md claude.md 技能 记忆 共享"),
        Option("skills.library", "skills", "技能与记忆", "Skills & Memory",
            "技能库与 SKILL.md 编辑器", "Skills Library & SKILL.md Editor",
            "新建、编辑或从本地目录 / ZIP / URL（支持 SHA-256 校验）导入 SKILL.md，并原子同步到各智能体目录。",
            "Create, edit, or import SKILL.md from folder, .zip, or URL (with SHA-256) and sync across agent targets.",
            "skill.md import zip url sha256 sync claude codex cursor opencode 技能 导入 同步",
            "Skills Library", "技能库"),
        Option("skills.memory", "skills", "技能与记忆", "Skills & Memory",
            "项目共享记忆与 AGENTS.md 冲突策略", "Project Memory & AGENTS.md Handling",
            "编辑全局与项目共享记忆 (.octopus/memory.md)，并配置现有 AGENTS.md 的引用、合并或启动注入策略。",
            "Edit global and project shared memory (.octopus/memory.md) and choose non-destructive AGENTS.md sync strategies.",
            "memory global project agents.md claude.md conflict merge reference 记忆 冲突 引用 合并",
            "Project Memory", "项目记忆"),

        // =====================================================================
        // 5. Usage Budget (budget)
        // =====================================================================
        Section("budget", "用量预算", "Usage Budget",
            "设定日/周/月硬预算上限、超限熔断动作、降级模型与异常波动预警。",
            "Configure daily/weekly/monthly spend caps, circuit-breaker actions, fallback models, and spike alerts.",
            "budget spend cost usd limit quota circuit breaker token spike 预算 费用 限额 熔断 降级"),
        Option("budget.guard", "budget", "用量预算", "Usage Budget",
            "启用硬预算熔断", "Enable Hard Budget Guard",
            "开启后，估算费用达到日 / 周 / 月任一上限即自动执行预设动作，防止无人值守循环失控。",
            "Automatically triggers the configured action when estimated spend reaches daily, weekly, or monthly limits.",
            "enable hard budget guard circuit breaker 启用 熔断 硬预算",
            "Enable hard budget guard", "启用硬预算熔断"),
        Option("budget.limits", "budget", "用量预算", "Usage Budget",
            "每日 / 每周 / 每月预算上限 (USD)", "Daily / Weekly / Monthly Limits (USD)",
            "分别设置每日、每周和每月的美元估算消费上限，也可按智能体或按项目独立限额。",
            "Set daily, weekly, and monthly USD spend caps globally, per agent, or per project.",
            "daily weekly monthly limit usd per agent per project bypass 每日 每周 每月 上限 按智能体 按项目 豁免",
            "Daily limit (USD)", "每日预算上限 (USD)", "Weekly limit (USD)", "每周预算上限 (USD)", "Monthly limit (USD)", "每月预算上限 (USD)"),
        Option("budget.action", "budget", "用量预算", "Usage Budget",
            "到达上限动作与降级模型", "Limit Action & Fallback Model",
            "选择超限时暂停所有智能体、仅暂停后台/委派智能体、降级到便宜模型或仅显示提醒。",
            "Choose to pause all agents, pause background/delegated agents, downgrade to a fallback model, or warn only.",
            "action pause fallback model downgrade warn spike multiplier token 动作 暂停 降级 模型 上下文 波动",
            "Action when limit reached", "到达上限时的动作", "Fallback model ID", "降级目标模型", "Single-turn spike multiplier", "单轮异常波动倍数"),

        // =====================================================================
        // 6. General (general)
        // =====================================================================
        Section("general", "通用", "General",
            "应用界面语言、开机自启、启动恢复、系统托盘与图片磁盘缓存。",
            "App language, launch at login, startup restore, system tray, and image cache.",
            "general language startup tray cache 通用 语言 启动 托盘 缓存"),
        Option("general.language", "general", "通用", "General",
            "界面语言", "Language",
            "切换整个 Octopus 应用界面的显示语言（简体中文 / English）。",
            "Switch the display language across the entire Octopus app (Simplified Chinese / English).",
            "language chinese english zh-cn en-us locale i18n 语言 中文 英文",
            "Language", "语言"),
        Option("general.launch-at-login", "general", "通用", "General",
            "登录时启动", "Launch at Login",
            "系统登录后自动启动 Octopus。",
            "Automatically start Octopus when you sign in to your computer.",
            "autostart startup boot login 开机 自启 启动",
            "Launch at login", "登录时启动"),
        Option("general.restore-items", "general", "通用", "General",
            "启动时恢复打开的项目与会话", "Restore Open Items on Startup",
            "重启 Octopus 后恢复上次关闭时打开的项目、终端与智能体标签页，以及自动恢复智能体会话。",
            "Restore projects, terminals, and optionally resume agent sessions when Octopus restarts.",
            "restore resume startup restart session tab 恢复 重启 会话",
            "Restore items on startup", "启动时恢复", "Resume agents on restart"),
        Option("general.tray", "general", "通用", "General",
            "系统托盘与关闭窗口行为", "System Tray & Close Window Action",
            "控制是否在系统托盘显示图标，以及点击窗口关闭按钮时最小化到托盘还是退出应用。",
            "Show a system tray icon and choose whether closing the window minimizes to tray or quits.",
            "tray minimize close quit menu bar background memory 系统托盘 最小化 关闭 退出 静默 后台 内存",
            "Show tray icon", "显示托盘", "Start minimized to tray", "启动时静默到托盘", "When closing window", "关闭窗口时"),
        Option("general.cache", "general", "通用", "General",
            "存储与图片缓存管理", "Storage & Image Cache",
            "查看 Markdown 与远程图片缓存占用、一键清空缓存以及设置磁盘缓存上限 (MB)。",
            "Inspect disk/memory cache usage for Markdown and remote images, clear cache, or adjust the disk limit.",
            "cache usage clear limit mb disk storage 缓存 清理 上限 存储",
            "Cache usage", "缓存用量", "Image cache limit", "图片缓存上限"),
        Option("general.backup", "general", "通用", "General",
            "配置备份与恢复", "Backup & Restore",
            "导出不含密钥与会话历史的应用配置包，或在预览校验后以合并/覆盖模式恢复。",
            "Export non-secret configuration backups and restore them with SHA-256 verification and Merge/Overwrite modes.",
            "backup restore export import sha256 config 备份 恢复 导出 导入 配置",
            "Export Backup", "Import Backup", "Backup & Restore", "备份与恢复"),

        // =====================================================================
        // 7. Workspaces (workspace-cleanup)
        // =====================================================================
        Section("workspace-cleanup", "工作区", "Workspaces",
            "管理 Git Worktree 工作区存储根目录与自动清理规则。",
            "Configure git worktree root directory and automatic workspace cleanup rules.",
            "workspace workspaces worktree git cleanup branch directory 工作区 分支 清理 目录"),
        Option("workspaces.directory", "workspace-cleanup", "工作区", "Workspaces",
            "工作区存储根目录", "Workspace Root Directory",
            "设置新建隔离 Git Worktree 工作区默认存放的本地目录。",
            "Choose the base directory where new isolated git worktrees are created.",
            "workspace root directory folder path worktree 存储 根目录 路径",
            "Workspace root directory", "工作区目录"),
        Option("workspaces.manual-cleanup", "workspace-cleanup", "工作区", "Workspaces",
            "手动清理工作区", "Manual Workspace Cleanup",
            "扫描并检查当前不再需要的历史 Worktree 工作区。",
            "Inspect and clean up stale or unused git worktree workspaces.",
            "manual cleanup inspect worktree 手动 清理 检查",
            "Manual cleanup", "手动清理"),
        Option("workspaces.auto-cleanup", "workspace-cleanup", "工作区", "Workspaces",
            "自动清理规则（已合并 / 未修改 / 长期不活跃）", "Automatic Cleanup Rules (Merged / Unchanged / Inactive)",
            "按规则自动清理已合并、未修改或超过指定天数不活跃的工作区，可配置删除已合并分支与检查前 fetch。",
            "Automatically delete merged, unchanged, or inactive worktrees; configure grace period, branch deletion, and fetch.",
            "auto cleanup merged unchanged inactive days grace interval delete branch fetch 自动 清理 合并 未修改 不活跃 分支",
            "Automatic cleanup", "自动清理"),

        // =====================================================================
        // 8. Sandboxes (sandboxes)
        // =====================================================================
        Section("sandboxes", "沙盒", "Sandboxes",
            "检测本地容器运行时并配置 Docker、Podman、Apple Container、OpenSandbox 与云端沙盒档案。",
            "Detect container runtimes and configure Docker, Podman, Apple Container, OpenSandbox, and cloud sandbox profiles.",
            "sandbox sandboxes container docker podman apple opensandbox cloud 沙盒 容器 隔离"),
        Option("sandboxes.runtimes", "sandboxes", "沙盒", "Sandboxes",
            "本地容器运行时检测", "Local Container Runtime Detection",
            "检测 Docker、Podman 与 Apple Container 在本机的安装和运行状态。",
            "Detect local availability of Docker, Podman, and Apple Container.",
            "docker podman apple container runtime detect 容器 运行时 检测",
            "Local container runtimes", "本地容器运行时"),
        Option("sandboxes.profiles", "sandboxes", "沙盒", "Sandboxes",
            "沙盒配置档案（镜像 / 资源限制 / 网络策略 / Git 挂载）", "Sandbox Profiles (Image / Resources / Network / Git Mount)",
            "配置容器镜像、Shell、CPU/内存/PIDs 限制、网络策略（允许/仅出站/断网）、端口、域名白名单与初始化命令。",
            "Configure image, shell, CPU/memory/PIDs limits, network policy (Allow/EgressOnly/Deny), ports, domains, and init scripts.",
            "sandbox profile image cpu memory pids network policy egress deny git mount lifecycle ports env allowlist domains init 镜像 网络 端口 白名单",
            "Sandboxes", "沙盒"),

        // =====================================================================
        // 9. Terminal (terminal)
        // =====================================================================
        Section("terminal", "终端", "Terminal",
            "配置内置终端的 Shell、字体、字号、终端配色、回看行数、粘贴确认、内联图片与 Shell 集成。",
            "Configure terminal shell, font, size, color theme, scrollback, paste confirmation, inline images, and shell integration.",
            "terminal shell zsh bash pwsh font scrollback paste image integration 终端 字体 配色"),
        Option("terminal.shell", "terminal", "终端", "Terminal",
            "终端 Shell 程序", "Terminal Shell",
            "自动检测系统默认 Shell 或指定自定义 Shell 可执行文件路径（如 zsh、bash、fish、pwsh）。",
            "Auto-detect default shell or specify a custom shell executable path (zsh, bash, fish, pwsh).",
            "shell zsh bash fish powershell pwsh path custom auto 终端 shell 路径",
            "Shell"),
        Option("terminal.font", "terminal", "终端", "Terminal",
            "终端字体与字号", "Terminal Font & Font Size",
            "设置终端等宽字体家族（Font Family）与字号大小（10–24），修改会立即应用到已打开终端。",
            "Set terminal monospace font family and font size (10–24); applies immediately to open terminals.",
            "font family size monospace jetbrains nerd 字体 字号 等宽",
            "Font", "字体", "Font size", "字号"),
        Option("terminal.theme", "terminal", "终端", "Terminal",
            "终端浅色与深色配色方案", "Terminal Light & Dark Themes",
            "由插件提供的独立终端调色板（含 16 色与选区高亮），支持浅色界面搭配深色终端。",
            "Independent terminal color palettes from plugins (16 ANSI colors & selection), including dark terminal in light mode.",
            "terminal theme color palette ansi dark light 终端 配色 主题",
            "Light terminal theme", "Dark terminal theme", "浅色终端配色", "深色终端配色"),
        Option("terminal.scrollback", "terminal", "终端", "Terminal",
            "回看行数 (Scrollback)", "Scrollback Lines",
            "设置每个终端保留的历史输出行数（100 到 100000 行）。",
            "Maximum number of history lines kept per terminal (100 to 100000).",
            "scrollback history buffer lines 回看 行数 历史 缓冲",
            "Scrollback lines", "回看行数"),
        Option("terminal.paste-confirm", "terminal", "终端", "Terminal",
            "多行粘贴确认", "Confirm Multiline Paste",
            "向终端粘贴多行文本前弹出确认提示，防止误执行多条命令。",
            "Ask for confirmation before pasting multiline text into a terminal.",
            "paste confirm multiline clipboard 粘贴 确认 多行",
            "Confirm multiline paste", "多行粘贴确认"),
        Option("terminal.inline-images", "terminal", "终端", "Terminal",
            "终端内联图片与缓存上限", "Terminal Inline Images & Memory Limit",
            "启用终端内联图片显示并设置内联图片内存缓存上限 (MB)。",
            "Enable inline image rendering in terminal and configure its memory cache limit (MB).",
            "inline image sixel iterm2 kitty memory mb 内联图片 缓存",
            "Terminal inline images", "终端内联图片", "Inline image cache limit (MB)", "内联图片缓存上限 (MB)"),
        Option("terminal.shell-integration", "terminal", "终端", "Terminal",
            "Shell 集成（命令块）", "Shell Integration (Command Blocks)",
            "启用 Shell 集成以识别命令边界与状态块，并可复制 shell 初始化代码片段。",
            "Enable shell integration for command blocks and inspect the shell init snippet.",
            "shell integration command block osc133 snippet 集成 命令块",
            "Shell integration", "Shell 集成"),

        // =====================================================================
        // 10. SSH hosts (ssh)
        // =====================================================================
        Section("ssh", "SSH 主机", "SSH hosts",
            "读取与管理 ~/.ssh/config 中的 SSH / Mosh / Telnet 远程主机配置。",
            "Inspect and manage SSH, Mosh, and Telnet hosts from ~/.ssh/config.",
            "ssh mosh telnet config host proxyjump key 主机 密钥 跳板机"),
        Option("ssh.hosts", "ssh", "SSH 主机", "SSH hosts",
            "SSH 配置文件与主机管理", "SSH Config File & Host Management",
            "添加、编辑、删除 ~/.ssh/config 主机（别名、主机名、端口、用户、私钥文件、ProxyJump 跳板机）并重新扫描。",
            "Add, edit, or delete hosts in ~/.ssh/config (alias, hostname, user, port, identity file, ProxyJump) and rescan.",
            "ssh config alias hostname user port identity file proxyjump mosh telnet rescan 配置文件 添加 编辑 跳板机 私钥",
            "Config file", "配置文件"),

        // =====================================================================
        // 11. Account & devices (account-devices)
        // =====================================================================
        Section("account-devices", "账号与设备", "Account & devices",
            "管理登录账号、Octopus Cloud 云主机、本机访问密码与账号下的设备列表。",
            "Manage signed-in account, Octopus Cloud host, device access password, and account devices.",
            "account devices login cloud password relay 账号 设备 登录 云主机 密码"),
        Option("account-devices.account", "account-devices", "账号与设备", "Account & devices",
            "当前登录账号与中继托管", "Signed-In Account & Relay Host",
            "查看当前 Octopus 账号信息并控制是否允许通过账号中继访问此电脑。",
            "View signed-in Octopus account details and toggle account relay host availability.",
            "account sign in relay host 账号 登录 中继",
            "Account", "账号"),
        Option("account-devices.cloud", "account-devices", "账号与设备", "Account & devices",
            "Octopus Cloud 云电脑", "Octopus Cloud Managed Computer",
            "开通、启动、休眠、重置或删除官方 Octopus Cloud 云主机，以及设置登录后自动启动云主机。",
            "Provision, start, stop, reset, or delete your Octopus Cloud computer and toggle auto-start.",
            "cloud computer host provision wake hibernate auto start 云主机 云电脑 开通 自动启动",
            "Auto-start Cloud when signed in", "登录账号时默认启动云主机"),
        Option("account-devices.password", "account-devices", "账号与设备", "Account & devices",
            "设备访问密码与已授权设备", "Device Access Password & Authorized Devices",
            "开启/关闭密码访问、显示或修改本机访问密码、改密时吊销旧授权，以及连接账号下的其他设备。",
            "Toggle password access, reveal/edit/regenerate device password, revoke on change, and connect other devices.",
            "password access reveal regenerate revoke device list 密码 访问 授权 设备列表",
            "Password access", "访问密码"),

        // =====================================================================
        // 12. Remote access (remote)
        // =====================================================================
        Section("remote", "宿主与共享", "Host & sharing",
            "配置本机局域网端口、中继服务器 (Relay)、二维码设备配对与已配对设备管理。",
            "Configure LAN access port, relay server, QR device pairing, and paired device revocation.",
            "remote access lan port relay pairing qr code host sharing 远程访问 宿主 共享 局域网 中继 配对 二维码"),
        Option("remote.lan", "remote", "宿主与共享", "Host & sharing",
            "本机名称、局域网访问与监听端口", "Device Name, LAN Access & Port",
            "设置远程识别名称，开启/关闭局域网直连监听与修改端口号，并查看本机监听地址。",
            "Set device display name, toggle LAN access, configure listening port, and view reachable addresses.",
            "device name lan port address listen 名称 局域网 端口 地址",
            "Device name", "设备名称", "LAN access", "局域网访问", "Port", "端口"),
        Option("remote.relay", "remote", "宿主与共享", "Host & sharing",
            "中继服务器 (Relay) 与 Access Key", "Relay Server & Access Key",
            "配置中继服务器地址（如 https://octoterm.si）、Access Key 登录及中继在线状态。",
            "Configure relay URL, access key sign-in, relay host switch, and live connection status.",
            "relay url access key sign in octoterm.si online status 中继 服务器 登录",
            "Relay address", "中继地址"),
        Option("remote.pairing", "remote", "宿主与共享", "Host & sharing",
            "配对新设备与撤销已配对设备", "Pair New Device & Revoke Access",
            "生成配对二维码与链接、核对 SAS 安全码批准连接，或撤销已配对设备的远程控制权限。",
            "Generate pairing QR code/link, verify SAS code requests, and revoke previously paired devices.",
            "pair pairing qr link sas revoke device 配对 二维码 链接 安全码 撤销",
            "Pair a new device", "配对新设备"),

        // =====================================================================
        // 13. Remote hosts (remote-hosts)
        // =====================================================================
        Section("remote-hosts", "远程主机", "Remote hosts",
            "添加、配对并连接其他运行 Octopus 的远程桌面或服务器主机。",
            "Pair with and connect to other computers running Octopus.",
            "remote hosts pair connect address sas 远程主机 配对 连接"),
        Option("remote-hosts.manage", "remote-hosts", "远程主机", "Remote hosts",
            "配对与管理远程主机", "Pair & Manage Remote Hosts",
            "输入目标主机地址进行安全码配对，或连接、断开、移除已保存的远程 Octopus 主机。",
            "Enter a target host address to pair via SAS verification, or connect, disconnect, and remove saved hosts.",
            "pair host address sas connect disconnect remove 配对 主机 地址 连接 断开 移除",
            "Add a host", "添加主机"),

        // =====================================================================
        // 14. Appearance (appearance)
        // =====================================================================
        Section("appearance", "外观", "Appearance",
            "设置明暗主题模式、界面布局密度、强调色以及界面字体与字号。",
            "Configure light/dark theme mode, interface density, accent color, and interface font and font size.",
            "appearance theme dark light system density compact comfortable accent font size typography workbench layout preset activity bar sidebar status bar 外观 主题 深色 浅色 密度 强调色 字体 字号 布局 预设 工作台 边栏 状态栏"),
        Option("appearance.theme", "appearance", "外观", "Appearance",
            "主题模式（跟随系统 / 浅色 / 深色）", "Theme (System / Light / Dark)",
            "切换应用整体外观为跟随系统、浅色或深色模式。",
            "Switch overall app appearance between System, Light, and Dark modes.",
            "theme system light dark mode 主题 跟随系统 浅色 深色 夜间",
            "Theme", "主题"),
        Option("appearance.density", "appearance", "外观", "Appearance",
            "界面布局密度（紧凑 / 舒适）", "Interface Density (Compact / Comfortable)",
            "调整侧边栏、设置页、卡片与列表的间距和信息密度。",
            "Adjust spacing and information density across sidebars, settings, cards, and lists.",
            "density compact comfortable spacing layout 密度 紧凑 舒适 间距",
            "Density", "布局密度"),
        Option("appearance.accent", "appearance", "外观", "Appearance",
            "强调色 (Accent Color)", "Accent Color",
            "选择界面按钮、选中态与高亮边框使用的主题强调色。",
            "Pick the accent color used for active buttons, selection states, and highlights.",
            "accent color neutral violet blue green amber orange coral rose 强调色 颜色",
            "Accent", "强调色"),
        Option("appearance.font", "appearance", "外观", "Appearance",
            "界面字体（跟随主题默认 / 本地字体）", "Interface Font (Theme Default / Local Font)",
            "选择使用主题自带字体或指定本地已安装字体替换应用界面字体。",
            "Follow the active theme's built-in font or override it with a locally installed system font.",
            "interface font family typeface local system theme default 界面字体 字体 本地字体 主题默认",
            "Interface font", "界面字体", "Font & size", "字体与字号"),
        Option("appearance.font-size", "appearance", "外观", "Appearance",
            "界面字号 (8–24)", "Interface Font Size (8–24)",
            "在 8–24 范围内调节全局界面基础字号，并支持一键恢复默认。",
            "Adjust the base interface font size from 8 to 24, with one-click reset to default.",
            "interface font size text scale 8 24 reset 界面字号 字号 字体大小 恢复默认",
            "Interface font size", "界面字号", "Font & size", "字体与字号"),

        // ---- Workbench layout customizer (embedded in the appearance page) ----
        Option("workbench-layout.presets", "appearance", "外观", "Appearance",
            "布局预设与主边栏风格", "Layout Presets & Primary Sidebar Style",
            "切换内置或插件提供的布局预设与左侧主边栏样式。",
            "Switch built-in or plugin-contributed layout presets and primary sidebar styles.",
            "layout presets sidebar style 布局 预设 边栏 风格",
            "布局预设", "Layout Presets"),
        Option("workbench-layout.slots", "appearance", "外观", "Appearance",
            "工作台槽位开关与区块排序", "Workbench Slots & Sidebar Sections",
            "显示或隐藏图标轨 (Activity Bar)、主边栏、辅助栏、状态栏，调整左侧菜单区块顺序并可恢复默认。",
            "Toggle Activity Bar, Primary/Secondary Sidebar, Status Bar, reorder sidebar sections, or reset defaults.",
            "activity bar primary sidebar secondary status bar slots sections order reset layout.json 图标轨 槽位 状态栏 排序 恢复默认",
            "槽位开关", "Workbench Slots"),

        // =====================================================================
        // 16. Shortcuts (shortcuts)
        // =====================================================================
        Section("shortcuts", "快捷键", "Shortcuts",
            "查看导航、标签页、终端与代码编辑器的全部键盘快捷键。",
            "View keyboard shortcuts for navigation, tabs, terminals, and the code editor.",
            "shortcuts keymap keybindings hotkey keyboard 快捷键 热键 键盘"),
        Option("shortcuts.navigation", "shortcuts", "快捷键", "Shortcuts",
            "导航与面板快捷键（侧边栏 / 右侧栏 / 分屏 / 设置 / 插件市场）", "Navigation & Panel Shortcuts (Sidebar / Split / Settings)",
            "切换侧边栏、切换右侧栏、向右分屏、打开设置与切换插件市场。",
            "Toggle sidebar, toggle right panel, split right, open settings, and toggle plugin marketplace.",
            "shortcut toggle sidebar right panel split settings marketplace 快捷键 侧边栏 右侧栏 分屏 设置 插件市场",
            "Toggle sidebar", "切换侧边栏"),
        Option("shortcuts.tabs-terminal", "shortcuts", "快捷键", "Shortcuts",
            "标签页与终端快捷键（新建终端 / 新建智能体 / 切换标签 / 终端查找）", "Tab & Terminal Shortcuts (New Terminal / Agent / Switch / Find)",
            "新建终端、新建默认智能体、关闭标签页、跳转到标签页 1–9、前后标签切换与终端内查找。",
            "New terminal, new default agent, close tab, jump to tab 1–9, previous/next tab, and find in terminal.",
            "shortcut new terminal agent close tab goto prev next find terminal 快捷键 新建终端 标签页 查找",
            "New terminal", "新建终端"),
        Option("shortcuts.editor", "shortcuts", "快捷键", "Shortcuts",
            "编辑器快捷键（查找 / 替换 / 跳转到行 / 多光标）", "Editor Shortcuts (Find / Replace / Go to Line / Multi-Cursor)",
            "编辑器内查找、替换、跳转到行、选中下一个相同词与选中所有相同词。",
            "Find in editor, replace in editor, go to line, add next occurrence, and select all occurrences.",
            "shortcut editor find replace go to line multi cursor occurrence 快捷键 编辑器 查找 替换 跳转 多光标",
            "Find in editor", "编辑器内查找"),
        Option("shortcuts.composer-send", "shortcuts", "快捷键", "Shortcuts",
            "发送与换行快捷键（Enter / Ctrl+Enter）", "Send & Newline Shortcut (Enter / Ctrl+Enter)",
            "在聊天输入框中选择使用 Enter 发送或 Ctrl+Enter / Cmd+Enter 发送、Enter 换行。",
            "Choose between Enter to send (Shift+Enter newline) and Ctrl+Enter / Cmd+Enter to send (Enter newline) in chat composers.",
            "shortcut send newline enter shift+enter ctrl+enter cmd+enter composer chat 发送 换行 回车 快捷键 输入框",
            "Send & newline shortcut", "发送与换行快捷键"),

        // =====================================================================
        // 17. Plugins (plugins)
        // =====================================================================
        Section("plugins", "插件", "Plugins",
            "管理内置与已安装插件、权限控制、插件主题、内置市场与开发 Skill。",
            "Manage built-in and installed plugins, permissions, themes, marketplace, and authoring Skill.",
            "plugin plugins marketplace extensions theme skill 插件 扩展 市场 权限 主题"),
        Option("plugins.manage", "plugins", "插件", "Plugins",
            "已安装插件、文件安装与权限管理", "Installed Plugins, File Install & Permissions",
            "从 .zip 安装插件、重新扫描插件目录、查看插件日志与单独开关插件权限。",
            "Install .zip plugins, rescan plugin folder, inspect logs, and toggle individual plugin permissions.",
            "install zip rescan folder permissions sensitive log reload uninstall 插件 安装 权限 日志 卸载",
            "Install from file", "从文件安装"),
        Option("plugins.themes", "plugins", "插件", "Plugins",
            "插件颜色主题（浅色 / 深色 / 终端配色）", "Plugin Color Themes (UI & Terminal Palettes)",
            "选择插件提供的浅色外观、深色外观及独立浅色/深色终端配色方案。",
            "Select plugin-provided light/dark UI themes and independent terminal color palettes.",
            "theme light dark terminal palette color scheme 颜色主题 浅色 深色 终端配色",
            "Color themes", "颜色主题"),
        Option("plugins.marketplace", "plugins", "插件", "Plugins",
            "插件发现市场与开发 Skill", "Plugin Marketplace & Authoring Skill",
            "浏览并安装/升级市场插件，或一键安装 Octopus 插件开发 Skill 到编程智能体。",
            "Browse and install/upgrade marketplace plugins, or install the plugin authoring Skill to coding agents.",
            "marketplace featured search install upgrade authoring skill 发现市场 插件市场 开发 skill",
            "Marketplace", "发现市场"),

        // =====================================================================
        // 18. Experiments (experiments)
        // =====================================================================
        Section("experiments", "实验性功能", "Experiments",
            "启用预览阶段特性：内置代码编辑器、差异对比编辑器与本地 LSP 语言服务器。",
            "Opt into preview features: built-in code editor, diff editor, and local LSP language servers.",
            "experiments preview beta monaco lsp diff editor 实验性功能 预览 编辑器 语言服务器"),
        Option("experiments.code-diff-editor", "experiments", "实验性功能", "Experiments",
            "内置代码编辑器与交互式差异对比编辑器", "Built-in Code Editor & Interactive Diff Editor",
            "启用基于 Monaco 的代码编辑器和交互式 Diff 对比编辑体验。",
            "Enable Monaco-based code editing and interactive diff editing.",
            "code editor diff editor monaco preview 代码编辑器 差异 对比",
            "Code editor", "代码编辑器", "Diff editor", "差异编辑器"),
        Option("experiments.lsp", "experiments", "实验性功能", "Experiments",
            "语言服务器协议 (LSP) 与本地语言服务器检测安装", "Language Server Protocol (LSP) & Server Detector",
            "开启本地 LSP 跳转与诊断补全，并检测或一键安装语言服务器（如 pyright、typescript-language-server、rust-analyzer 等）。",
            "Enable local LSP diagnostics/navigation and detect or install language servers on PATH.",
            "lsp language server pyright typescript rust-analyzer gopls clangd rescan install 语言服务器 检测 安装",
            "Language server", "语言服务器"),
        Option("experiments.inline-completion", "experiments", "实验性功能", "Experiments",
            "编辑器内联 AI Tab 补全（灰字建议）", "Inline AI Tab Completion (Ghost Text)",
            "默认关闭；开启后在编辑器打字停顿时显示灰字补全建议（Tab 接受、Esc 拒绝、Alt+] 切换候选），支持远程文件隐私开关。",
            "Opt-in ghost-text code completions in the editor (Tab accept, Esc dismiss, Alt+] next candidate) with remote-file privacy toggle.",
            "inline ai tab completion ghost text autocomplete copilot ssh remote 补全 灰字 内联 自动补全",
            "Inline AI Tab completion", "编辑器内联 AI Tab 补全"),

        // =====================================================================
        // 19. About (about)
        // =====================================================================
        Section("about", "关于", "About",
            "查看 Octopus 版本号、自动更新与通道设置、官方链接、数据目录与诊断信息。",
            "View Octopus version, update mode and channel, official links, data directories, and diagnostics.",
            "about version update channel changelog diagnostics directory 关于 版本 更新 通道 诊断 目录"),
        Option("about.updates", "about", "关于", "About",
            "软件更新（检查更新 / 自动更新模式 / 更新通道）", "Software Updates (Check / Auto Mode / Channel)",
            "检查新版本、配置自动下载安装策略以及切换正式版/预览版更新通道。",
            "Check for updates, choose automatic update behavior, and switch between stable and preview channels.",
            "update check automatic channel stable preview release 更新 检查 自动更新 正式版 预览版",
            "Automatic updates", "自动更新", "Channel", "更新通道"),
        Option("about.links-diagnostics", "about", "关于", "About",
            "官方链接、数据/缓存目录与复制诊断信息", "Links, Data/Cache Directories & Copy Diagnostics",
            "访问官网、GitHub、更新日志与问题反馈，打开数据/缓存目录或一键复制运行时诊断信息。",
            "Open website, GitHub, changelog, issues, reveal data/cache directories, or copy diagnostics.",
            "website github changelog feedback data directory cache directory diagnostics copy 官网 仓库 日志 反馈 数据目录 缓存目录 诊断",
            "Data folder", "数据目录", "Cache folder", "缓存目录"),
    ];

    private static SettingsSearchEntry Section(
        string sectionKey,
        string titleZh,
        string titleEn,
        string descriptionZh,
        string descriptionEn,
        string keywords) =>
        new(
            Id: $"{sectionKey}.section",
            SectionKey: sectionKey,
            SectionTitleZh: titleZh,
            SectionTitleEn: titleEn,
            TitleZh: titleZh,
            TitleEn: titleEn,
            DescriptionZh: descriptionZh,
            DescriptionEn: descriptionEn,
            Keywords: keywords,
            IsSectionOverview: true,
            MatchHints: []);

    private static SettingsSearchEntry Option(
        string id,
        string sectionKey,
        string sectionTitleZh,
        string sectionTitleEn,
        string titleZh,
        string titleEn,
        string descriptionZh,
        string descriptionEn,
        string keywords,
        params string[] matchHints) =>
        new(
            Id: id,
            SectionKey: sectionKey,
            SectionTitleZh: sectionTitleZh,
            SectionTitleEn: sectionTitleEn,
            TitleZh: titleZh,
            TitleEn: titleEn,
            DescriptionZh: descriptionZh,
            DescriptionEn: descriptionEn,
            Keywords: keywords,
            IsSectionOverview: false,
            MatchHints: matchHints);

    /// <summary>
    /// Searches the static catalog across both Chinese and English fields for all whitespace-separated tokens in
    /// <paramref name="query"/> and orders matches by relevance.
    /// </summary>
    public static IReadOnlyList<SettingsSearchResult> Search(
        string? query,
        IReadOnlyDictionary<string, SettingsSectionViewModel>? sectionsByKey = null,
        Action<SettingsSearchResult>? onSelect = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return [];
        }

        var normalizedQuery = string.Join(' ', tokens);
        var results = new List<(SettingsSearchResult Result, int Order)>();
        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            SettingsSectionViewModel? section = null;
            sectionsByKey?.TryGetValue(entry.SectionKey, out section);
            var liveSectionTitle = section?.Title;

            var score = ScoreEntry(entry, liveSectionTitle, normalizedQuery, tokens);
            if (score <= 0)
            {
                continue;
            }

            var localizedSectionTitle = liveSectionTitle ?? SettingsText.Get(entry.SectionTitleZh, entry.SectionTitleEn);
            var localizedTitle = SettingsText.Get(entry.TitleZh, entry.TitleEn);
            var localizedDesc = SettingsText.Get(entry.DescriptionZh, entry.DescriptionEn);

            SettingsSearchResult? result = null;
            result = new SettingsSearchResult
            {
                Id = entry.Id,
                SectionKey = entry.SectionKey,
                SectionIcon = section?.Icon ?? LucideIconKind.SlidersHorizontal,
                SectionTitle = localizedSectionTitle,
                Title = localizedTitle,
                Description = localizedDesc,
                IsSectionOverview = entry.IsSectionOverview,
                MatchHints = entry.MatchHints,
                Score = score,
                SelectCommand = new RelayCommand(() => onSelect?.Invoke(result!)),
            };
            results.Add((result, i));
        }

        return results
            .OrderByDescending(x => x.Result.Score)
            .ThenBy(x => x.Order)
            .Select(x => x.Result)
            .ToList();
    }

    private static int ScoreEntry(SettingsSearchEntry entry, string? liveSectionTitle, string normalizedQuery, string[] tokens)
    {
        var total = 0;
        foreach (var token in tokens)
        {
            var tokenScore = 0;

            tokenScore = Math.Max(tokenScore, ScoreField(entry.TitleZh, token, exact: 120, prefix: 80, contains: 50));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.TitleEn, token, exact: 120, prefix: 80, contains: 50));

            if (!string.IsNullOrWhiteSpace(liveSectionTitle))
            {
                tokenScore = Math.Max(tokenScore, ScoreField(liveSectionTitle, token, exact: 95, prefix: 65, contains: 35));
            }

            tokenScore = Math.Max(tokenScore, ScoreField(entry.SectionTitleZh, token, exact: 90, prefix: 60, contains: 32));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.SectionTitleEn, token, exact: 90, prefix: 60, contains: 32));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.SectionKey, token, exact: 90, prefix: 55, contains: 28));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.Keywords, token, exact: 55, prefix: 35, contains: 25));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.DescriptionZh, token, exact: 30, prefix: 20, contains: 14));
            tokenScore = Math.Max(tokenScore, ScoreField(entry.DescriptionEn, token, exact: 30, prefix: 20, contains: 14));

            if (tokenScore == 0)
            {
                return 0;
            }

            total += tokenScore;
        }

        if (tokens.Length > 1)
        {
            total += Math.Max(
                ScoreField(entry.TitleZh, normalizedQuery, exact: 150, prefix: 110, contains: 75),
                ScoreField(entry.TitleEn, normalizedQuery, exact: 150, prefix: 110, contains: 75));
            if (!entry.IsSectionOverview)
            {
                total += 20;
            }
        }
        else if (entry.IsSectionOverview)
        {
            // Keep section overviews at the top for single-token section queries.
            total += 4;
        }

        return total;
    }

    private static int ScoreField(string? field, string token, int exact, int prefix, int contains)
    {
        if (string.IsNullOrEmpty(field))
        {
            return 0;
        }
        if (string.Equals(field, token, StringComparison.OrdinalIgnoreCase))
        {
            return exact;
        }
        if (field.StartsWith(token, StringComparison.OrdinalIgnoreCase))
        {
            return prefix;
        }
        if (field.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return contains;
        }
        return 0;
    }
}
