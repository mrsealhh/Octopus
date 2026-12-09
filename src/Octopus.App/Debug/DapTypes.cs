using System.Text.Json;

namespace Octopus.App.Debug;

/// <summary>DAP adapter capabilities returned from <c>initialize</c>.</summary>
public sealed record DapCapabilities(
    bool SupportsConfigurationDoneRequest = false,
    bool SupportsTerminateRequest = false,
    bool SupportsEvaluateForHovers = false,
    bool SupportsSetVariable = false,
    bool SupportsRestartRequest = false,
    bool SupportsConditionalBreakpoints = false);

/// <summary>Arguments sent in the DAP <c>initialize</c> request.</summary>
public sealed record DapInitializeOptions(
    string AdapterId = "coreclr",
    string ClientId = "octopus",
    string ClientName = "Octopus",
    bool LinesStartAt1 = true,
    bool ColumnsStartAt1 = true,
    string PathFormat = "path",
    bool SupportsVariableType = true,
    bool SupportsRunInTerminalRequest = false);

/// <summary>Arguments sent in the DAP <c>launch</c> request.</summary>
public sealed record DapLaunchRequest(
    string Program,
    IReadOnlyList<string>? Args = null,
    string? Cwd = null,
    IReadOnlyDictionary<string, string>? Env = null,
    bool StopAtEntry = false,
    string? Console = "internalConsole",
    bool? JustMyCode = null,
    bool NoDebug = false,
    string AdapterType = "coreclr",
    string? Name = null);

/// <summary>Arguments sent in the DAP <c>attach</c> request.</summary>
public sealed record DapAttachRequest(
    int? ProcessId = null,
    string AdapterType = "coreclr",
    string? Name = null,
    IReadOnlyDictionary<string, string>? ExtraStringArguments = null);

/// <summary>Source breakpoint sent in <c>setBreakpoints</c>.</summary>
public sealed record DapSourceBreakpoint(
    int Line,
    string? Condition = null,
    string? HitCondition = null,
    string? LogMessage = null);

/// <summary>DAP <c>Source</c> object.</summary>
public sealed record DapSource(
    string? Name,
    string? Path,
    int? SourceReference = null);

/// <summary>Breakpoint descriptor returned by <c>setBreakpoints</c> or <c>breakpoint</c> events.</summary>
public sealed record DapBreakpoint(
    int? Id,
    bool Verified,
    int? Line,
    string? Message = null,
    DapSource? Source = null);

/// <summary>Thread descriptor returned by <c>threads</c>.</summary>
public sealed record DapThread(int Id, string Name);

/// <summary>Stack frame descriptor returned by <c>stackTrace</c>.</summary>
public sealed record DapStackFrame(
    int Id,
    string Name,
    DapSource? Source,
    int Line,
    int Column)
{
    public string DisplayLocation
    {
        get
        {
            var file = Source?.Name;
            if (string.IsNullOrWhiteSpace(file) && !string.IsNullOrWhiteSpace(Source?.Path))
            {
                file = System.IO.Path.GetFileName(Source.Path);
            }
            return string.IsNullOrWhiteSpace(file)
                ? $"line {Line}"
                : $"{file}:{Line}";
        }
    }
}

/// <summary>Variable scope descriptor returned by <c>scopes</c>.</summary>
public sealed record DapScope(
    string Name,
    int VariablesReference,
    bool Expensive,
    int? NamedVariables = null,
    int? IndexedVariables = null);

/// <summary>Variable descriptor returned by <c>variables</c>.</summary>
public sealed record DapVariable(
    string Name,
    string Value,
    string? Type,
    int VariablesReference,
    string? EvaluateName = null)
{
    public bool HasChildren => VariablesReference > 0;
}

/// <summary>Result of DAP <c>evaluate</c>.</summary>
public sealed record DapEvaluateResult(
    string Result,
    string? Type,
    int VariablesReference);

/// <summary>Raw DAP event envelope.</summary>
public sealed record DapEvent(string EventName, JsonElement? Body);

/// <summary>Parsed DAP <c>stopped</c> event.</summary>
public sealed record DapStoppedEvent(
    string Reason,
    int? ThreadId,
    string? Description,
    string? Text,
    bool AllThreadsStopped,
    IReadOnlyList<int> HitBreakpointIds);

/// <summary>Parsed DAP <c>continued</c> event.</summary>
public sealed record DapContinuedEvent(int ThreadId, bool AllThreadsContinued);

/// <summary>Parsed DAP <c>terminated</c> event.</summary>
public sealed record DapTerminatedEvent(bool Restart);

/// <summary>Parsed DAP <c>exited</c> event.</summary>
public sealed record DapExitedEvent(int ExitCode);

/// <summary>Parsed DAP <c>output</c> event.</summary>
public sealed record DapOutputEvent(
    string Category,
    string Output,
    DapSource? Source,
    int? Line);

/// <summary>Parsed DAP <c>breakpoint</c> event.</summary>
public sealed record DapBreakpointEvent(string Reason, DapBreakpoint Breakpoint);

/// <summary>Raised when a DAP adapter rejects a request (<c>success: false</c>).</summary>
public sealed class DapProtocolException(string command, string message, JsonElement? body = null)
    : Exception(string.IsNullOrWhiteSpace(message) ? $"DAP request '{command}' failed." : message)
{
    public string Command { get; } = command;
    public JsonElement? Body { get; } = body;
}

/// <summary>Raised when the underlying DAP stdio stream closes before a response arrives.</summary>
public sealed class DapDisconnectedException(string message = "Debug adapter connection closed.", Exception? inner = null)
    : Exception(message, inner);
