using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// What a command can write: text, an object, an error or a widget.
/// </summary>
public abstract record TerminalOutput;
public sealed record TextOutput(OutputBlock Block) : TerminalOutput;
public sealed record ObjectOutput(ObjectData Data) : TerminalOutput;
public sealed record ErrorOutput(string Message) : TerminalOutput;
public sealed record WidgetOutput(WidgetData Data) : TerminalOutput;

/// <summary>
/// Structured data for rich widget rendering in the frontend.
/// </summary>
public sealed record WidgetData
{
    public required string Kind { get; init; }
    public required Dictionary<string, object?> Data { get; init; }
}
