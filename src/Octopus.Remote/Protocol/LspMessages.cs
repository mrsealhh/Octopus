namespace Octopus.Remote.Protocol;

/// <summary>Starts a stdio Language Server Protocol process on the host, bridged over <see cref="Channel"/>.</summary>
public sealed class LspStartMessage
{
    public uint Channel { get; set; }
    public string ServerId { get; set; } = "";
    public string Executable { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string WorkingDirectory { get; set; } = "";
}

public sealed class LspStartResultMessage
{
    public string SessionId { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
}

public sealed class LspStopMessage
{
    public string SessionId { get; set; } = "";
}
