namespace BeagleTerm.PowerShell.Prompts;

/// <summary>What a console prompt asks for. See <see cref="BeagleHostUserInterface"/> for which host call makes which.</summary>
public enum ConsolePromptKind
{
    /// <summary>One or more named values: <c>Read-Host</c>, <c>$Host.UI.Prompt</c>, a missing mandatory parameter.</summary>
    Fields,
    /// <summary>A user name and a password: <c>Get-Credential</c>, <c>$Host.UI.PromptForCredential</c>.</summary>
    Credential,
    /// <summary>One of (or, when <see cref="ConsolePromptRequest.MultipleChoice"/>, several of) a list: <c>-Confirm</c>, <c>PromptForChoice</c>.</summary>
    Choice,
}

/// <summary>
/// One value a prompt asks for. <see cref="Secure"/> fields are typed into a masked input and their value is never
/// echoed, recorded or logged: what the host hands PowerShell for them is a <see cref="System.Security.SecureString"/>.
/// </summary>
/// <param name="Name">The key the answer carries the value under (a <c>FieldDescription</c>'s name; empty for <c>Read-Host</c>).</param>
/// <param name="Label">What the user is shown.</param>
/// <param name="IsList">The parameter takes several values (<c>string[]</c>): one per line of the answer.</param>
public sealed record ConsolePromptField(
    string Name,
    string Label,
    bool Secure = false,
    string? HelpMessage = null,
    string? DefaultValue = null,
    bool IsList = false);

/// <summary>One option of a <see cref="ConsolePromptKind.Choice"/> prompt; <see cref="Label"/> keeps PowerShell's <c>&amp;</c> hotkey marker.</summary>
public sealed record ConsolePromptChoice(string Label, string? HelpMessage = null);

/// <summary>A question the running command asked through the host. Carries no secret: only what is shown.</summary>
public sealed record ConsolePromptRequest(
    ConsolePromptKind Kind,
    string? Caption,
    string? Message,
    IReadOnlyList<ConsolePromptField> Fields,
    IReadOnlyList<ConsolePromptChoice>? Choices = null,
    IReadOnlyList<int>? DefaultChoices = null,
    bool MultipleChoice = false)
{
    /// <summary>Whether any field is masked: the answer then holds a value that must never be shown or kept.</summary>
    public bool HasSecureField => Fields.Any(f => f.Secure);
}

/// <summary>
/// The user's answer. <see cref="Values"/> holds plaintext while it crosses into the host, which turns a secure field's
/// value into a <see cref="System.Security.SecureString"/> at once; nothing else may keep or log it.
/// </summary>
public sealed record ConsolePromptAnswer(
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<int>? Choices = null)
{
    public static ConsolePromptAnswer ForChoices(params int[] choices) =>
        new(new Dictionary<string, string>(), choices);
}

/// <summary>
/// Who answers a command's prompts: set for one command's turn on the runspace (<see cref="PowerShellHost.ExecuteAsync"/>),
/// and absent for every caller that has no person behind it, whose prompts then fail at once
/// (<see cref="BeagleHostUserInterface.NoAnswererMessage"/>).
/// </summary>
public interface IConsolePromptHandler
{
    /// <summary>
    /// Asks, and waits for the answer. A refusal to wait any longer — the user cancelled, nobody answered in time, the
    /// command was stopped — is an <see cref="OperationCanceledException"/>, which stops the pipeline.
    /// </summary>
    Task<ConsolePromptAnswer> AskAsync(ConsolePromptRequest request, CancellationToken cancellationToken);
}
