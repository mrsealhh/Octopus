using System.Collections.Frozen;
using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents;

/// <summary>Built-in definitions (embedded JSON) merged with the user's <c>agents/*.json</c>.</summary>
public sealed class AgentCatalog : IAgentCatalog
{
    /// <summary>Order of the built-in agents in lists; custom ones follow.</summary>
    private static readonly string[] BuiltInOrder =
    [
        "claude", "codex", "agy", "grok", "opencode", "cursor", "muse", "gemini", "copilot",
        "amp", "droid", "aider", "qwen", "kiro", "goose", "crush", "kimi",
        "cline", "kilo", "auggie", "codebuddy", "qoder", "qoder-cn", "vibe", "pi", "openhands",
        "continue", "junie", "letta", "codebuff", "nanocoder", "jules", "omp",
        "devin", "hermes", "autohand", "mimo", "vtcode", "bob", "stakpak", "minimax",
        "glm", "comate", "trae", "doubao", "dimcode", "cortex", "poolside", "deepagents", "fast-agent",
        "dirac", "sigit", "nova", "kimchi", "harn", "crow", "corust", "minion",
        "agoragentic", "oz", "forge", "openclaw"
    ];

    private static readonly Lazy<(IReadOnlyList<AgentDefinition> Definitions, FrozenDictionary<string, AgentDefinition> ById, IReadOnlyList<string> Errors)> CachedBuiltIns =
        new(LoadBuiltInOnce, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly IAppPaths _paths;
    private readonly Lock _gate = new();
    private IReadOnlyList<AgentDefinition> _definitions = [];
    private IReadOnlyDictionary<string, AgentDefinition> _byId = FrozenDictionary<string, AgentDefinition>.Empty;
    private FrozenDictionary<string, AgentDefinition> _builtIns = FrozenDictionary<string, AgentDefinition>.Empty;
    private IReadOnlyList<string> _loadErrors = [];

    private readonly IReadOnlyList<IAgentDefinitionSource> _sources;

    public AgentCatalog(IAppPaths paths, IEnumerable<IAgentDefinitionSource>? sources = null)
    {
        _paths = paths;
        _sources = sources?.ToList() ?? [];
        foreach (var source in _sources) source.Changed += (_, _) => Reload();
        Reload();
    }

    public IReadOnlyList<AgentDefinition> Definitions => _definitions;

    /// <summary>Files that could not be loaded at the last (re)load, one message each.</summary>
    public IReadOnlyList<string> LoadErrors => _loadErrors;

    public event EventHandler? Changed;

    public AgentDefinition? Find(string agentId) =>
        _byId.TryGetValue(agentId, out var def) ? def : null;

    public AgentDefinition? FindBuiltIn(string agentId) =>
        _builtIns.TryGetValue(agentId, out var def) ? def : null;

    /// <summary>Looks up a built-in agent definition from the embedded catalog without requiring an <see cref="IAppPaths"/> instance.</summary>
    public static AgentDefinition? FindBuiltInDefinition(string agentId) =>
        !string.IsNullOrEmpty(agentId) && CachedBuiltIns.Value.ById.TryGetValue(agentId, out var def) ? def : null;

    public void Reload()
    {
        var (builtInList, builtInById, builtInErrors) = CachedBuiltIns.Value;
        var errors = new List<string>(builtInErrors);
        List<AgentDefinition>? list = null;
        Dictionary<string, int>? indexById = null;

        (List<AgentDefinition> List, Dictionary<string, int> IndexById) EnsureMutableList()
        {
            if (list is not null && indexById is not null)
            {
                return (list, indexById);
            }
            list = [with(capacity: builtInList.Count + 8)];
            indexById = new Dictionary<string, int>(builtInList.Count + 8, StringComparer.OrdinalIgnoreCase);
            foreach (var builtIn in builtInList)
            {
                indexById[builtIn.Id] = list.Count;
                list.Add(builtIn);
            }
            return (list, indexById);
        }

        // Plugins add agents; one with an id that is already taken is left out (it would change what a person chose).
        foreach (var def in LoadFromSources(errors))
        {
            var exists = indexById is not null ? indexById.ContainsKey(def.Id) : builtInById.ContainsKey(def.Id);
            if (exists)
            {
                errors.Add($"{def.OriginName}: the agent \"{def.Id}\" already exists and is not replaced by a plugin.");
                continue;
            }
            var (mutableList, mutableIndex) = EnsureMutableList();
            mutableIndex[def.Id] = mutableList.Count;
            mutableList.Add(def);
        }

        foreach (var def in LoadUser(errors))
        {
            var (mutableList, mutableIndex) = EnsureMutableList();
            if (mutableIndex.TryGetValue(def.Id, out var index))
            {
                // User files replace how a built-in agent is launched, but host integration blocks they do not
                // mention still come from the built-in definition. The editor writes complete snapshots, so without
                // this an old copy would silently lose newly added signals, account discovery or official probes.
                // Writing an explicit empty block remains an opt-out.
                var existing = mutableList[index];
                if (existing is { IsCustom: false, Origin: null })
                {
                    def.Signals ??= existing.Signals;
                    def.Accounts ??= existing.Accounts;
                    def.ProviderSupport ??= existing.ProviderSupport;
                    def.Probes ??= existing.Probes;
                    def.ModelVendor ??= existing.ModelVendor;
                    MergePermissionModeMappings(def, existing);
                }
                mutableList[index] = def;
            }
            else
            {
                mutableIndex[def.Id] = mutableList.Count;
                mutableList.Add(def);
            }
        }

        IReadOnlyList<AgentDefinition> definitions;
        IReadOnlyDictionary<string, AgentDefinition> byId;
        if (list is null)
        {
            definitions = builtInList;
            byId = builtInById;
        }
        else
        {
            var customById = new Dictionary<string, AgentDefinition>(list.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var def in list) customById[def.Id] = def;
            definitions = list;
            byId = customById;
        }

        lock (_gate)
        {
            _definitions = definitions;
            _byId = byId;
            _builtIns = builtInById;
            _loadErrors = errors;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The unified-permission-mode → agent-mode map is user-interface metadata, not launch behavior: an editor
    /// snapshot written before a built-in update would otherwise freeze with a partial map and bring back the
    /// duplicate Mode picker it exists to prevent. Missing entries are filled from the current built-in while the
    /// user's own values always win; an explicitly empty map stays empty as an opt-out.
    /// </summary>
    private static void MergePermissionModeMappings(AgentDefinition def, AgentDefinition builtIn)
    {
        if (def.Acp is null || builtIn.Acp is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(def.Acp.PermissionConfigId) && !string.IsNullOrWhiteSpace(builtIn.Acp.PermissionConfigId))
        {
            def.Acp.PermissionConfigId = builtIn.Acp.PermissionConfigId;
        }
        if (builtIn.Acp.PermissionModes is not { Count: > 0 } builtInModes)
        {
            return;
        }
        if (def.Acp.PermissionModes is null)
        {
            def.Acp.PermissionModes = new Dictionary<string, string>(builtInModes, StringComparer.Ordinal);
            return;
        }
        if (def.Acp.PermissionModes.Count == 0)
        {
            return;
        }
        foreach (var (key, value) in builtInModes)
        {
            def.Acp.PermissionModes.TryAdd(key, value);
        }
    }

    private static int OrderOf(string id)
    {
        var i = Array.IndexOf(BuiltInOrder, id);
        return i < 0 ? int.MaxValue : i;
    }

    private static (IReadOnlyList<AgentDefinition> Definitions, FrozenDictionary<string, AgentDefinition> ById, IReadOnlyList<string> Errors) LoadBuiltInOnce()
    {
        var errors = new List<string>();
        List<AgentDefinition> list = [with(capacity: BuiltInOrder.Length)];
        var assembly = typeof(AgentCatalog).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!name.Contains(".Catalog.", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }
            AgentDefinition? def = null;
            try
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                def = JsonSerializer.Deserialize(stream, AgentJsonContext.Default.AgentDefinition);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                errors.Add($"{name}: {ex.Message}");
            }
            if (def is not null && Validate(def, name, errors))
            {
                list.Add(def);
            }
        }
        list.Sort((a, b) => OrderOf(a.Id).CompareTo(OrderOf(b.Id)));
        var byIdMap = new Dictionary<string, AgentDefinition>(list.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var def in list) byIdMap[def.Id] = def;
        return (list, byIdMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), errors);
    }

    private IEnumerable<AgentDefinition> LoadFromSources(List<string> errors)
    {
        foreach (var source in _sources)
        {
            foreach (var file in source.Files)
            {
                AgentDefinition? def = null;
                try
                {
                    def = JsonSerializer.Deserialize(File.ReadAllText(file.Path), AgentJsonContext.Default.AgentDefinition);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{file.OriginName} ({Path.GetFileName(file.Path)}): {ex.Message}");
                }
                if (def is not null && Validate(def, $"{file.OriginName} ({Path.GetFileName(file.Path)})", errors))
                {
                    def.Origin = file.Origin;
                    def.OriginName = file.OriginName;
                    yield return def;
                }
            }
        }
    }

    private IEnumerable<AgentDefinition> LoadUser(List<string> errors)
    {
        string directory;
        try
        {
            directory = Path.Combine(_paths.DataDirectory, "agents");
            if (!Directory.Exists(directory))
            {
                yield break;
            }
        }
        catch (Exception ex)
        {
            errors.Add($"agents folder: {ex.Message}");
            yield break;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{directory}: {ex.Message}");
            yield break;
        }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            AgentDefinition? def = null;
            try
            {
                var text = File.ReadAllText(file);
                def = JsonSerializer.Deserialize(text, AgentJsonContext.Default.AgentDefinition);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
            if (def is not null && Validate(def, Path.GetFileName(file), errors))
            {
                def.IsCustom = true;
                yield return def;
            }
        }
    }

    private static bool Validate(AgentDefinition def, string source, List<string> errors)
    {
        NormalizeDetection(def);
        if (string.IsNullOrWhiteSpace(def.Id))
        {
            errors.Add($"{source}: missing id");
            return false;
        }
        if (string.IsNullOrWhiteSpace(def.Name))
        {
            def.Name = def.Id;
        }
        return true;
    }

    /// <summary>
    /// A hand-written or migrated file can carry <c>"detect": null</c> or a null list. Keep the definition usable for
    /// editing and launch planning: no names means nothing is detected, and the defaults match an omitted block.
    /// </summary>
    private static void NormalizeDetection(AgentDefinition def)
    {
        // Remember an explicit null before filling it in: an inherited route must not reinterpret this file as if it
        // had declared the built-in detection names.
        def.HasMalformedDetection = def.Detect is null || def.Detect.Executables is null;
        def.Detect ??= new AgentDetect();
        var detect = def.Detect;
        detect.Executables ??= [];
        detect.Executables = detect.Executables.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        detect.VersionArgs ??= ["--version"];
        detect.ExtraDirs ??= [];
        detect.ExtraDirs = detect.ExtraDirs.Where(directory => !string.IsNullOrWhiteSpace(directory)).ToList();
        detect.ProbeEnv ??= [];
        detect.InstallHints ??= [];
    }
}
