using System.Collections.ObjectModel;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Security;

namespace BeagleTerm.PowerShell.Prompts;

/// <summary>
/// The <see cref="PSHost"/> a session's runspace runs under.
///
/// <para>
/// A runspace created without a host gets PowerShell's internal <c>DefaultHost</c>, whose <c>UI</c> is null: every
/// command that asks the user anything — <c>Read-Host</c>, <c>Get-Credential</c>, <c>-Confirm</c>, a missing mandatory
/// parameter, <c>$Host.UI.PromptForChoice</c> — failed with "A command that prompts the user failed because the host
/// program or the command type does not support user interaction". This host has a user interface whose prompts are
/// answered by whoever started the running command (<see cref="IConsolePromptHandler"/>): the window's console block
/// for a command typed there, nobody for an automated caller, whose prompts still fail at once — with a message that
/// says why (<see cref="BeagleHostUserInterface.NoAnswererMessage"/>).
/// </para>
/// <para>
/// Output reaches the block through the pipeline's streams, and PowerShell repeats some of it to the host, so the host
/// shows only what no stream carried: a line such as the one <c>-WhatIf</c> prints
/// (<see cref="BeagleHostUserInterface.WriteLine(string)"/>). There is no raw UI, so <c>$Host.UI.RawUI</c> calls fail as
/// with the default host this replaces, and nothing sizes its output by a console width.
/// </para>
/// </summary>
public sealed class BeagleHost : PSHost
{
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

    public const string HostName = "BeagleTerm";

    public BeagleHostUserInterface Prompts { get; } = new();

    public override string Name => HostName;
    public override Version Version { get; } = typeof(BeagleHost).Assembly.GetName().Version ?? new Version(1, 0);
    public override Guid InstanceId => _instanceId;
    public override PSHostUserInterface UI => Prompts;
    public override CultureInfo CurrentCulture => _culture;
    public override CultureInfo CurrentUICulture => _uiCulture;

    // As DefaultHost: `exit` at the top level of a command ends the command, never the daemon.
    public override void SetShouldExit(int exitCode) { }
    public override void EnterNestedPrompt() => throw new NotSupportedException("Nested prompts are not supported in a BeagleTerm console.");
    public override void ExitNestedPrompt() => throw new NotSupportedException("Nested prompts are not supported in a BeagleTerm console.");
    public override void NotifyBeginApplication() { }
    public override void NotifyEndApplication() { }
}

/// <summary>
/// The prompts of <see cref="BeagleHost"/>. A command's turn on the runspace installs who answers them
/// (<see cref="Begin"/>); outside a turn, or for a turn with no answerer, a prompt fails at once.
///
/// <para>
/// Every prompt is asked on the pipeline's own thread, which blocks until the answer, a cancel or the turn's end.
/// That is what a console does, and it is what keeps the exec gate's meaning: the prompt is part of the command's
/// turn, and nothing else runs on the runspace while it waits.
/// </para>
/// </summary>
public sealed class BeagleHostUserInterface : PSHostUserInterface, IHostUISupportsMultipleChoiceSelection
{
    private sealed class Turn(IConsolePromptHandler? handler, CancellationToken token, Action<string>? showLine) : IDisposable
    {
        public Action<string>? ShowLine { get; } = showLine;

        /// <summary>The text of the information record just written, which PowerShell repeats to the host next.</summary>
        public string? OnStream;

        public IConsolePromptHandler? Handler { get; } = handler;
        public CancellationToken Token { get; } = token;
        public BeagleHostUserInterface? Owner;

        public void Dispose()
        {
            if (Owner is { } owner) Interlocked.CompareExchange(ref owner._turn, null, this);
        }
    }

    private Turn? _turn;

    /// <summary>The error a prompt fails with when nobody can answer it.</summary>
    public const string NoAnswererMessage =
        "This command asked for input, but it was not run from a BeagleTerm console block that can show a prompt " +
        "(automated callers — MCP powershell_exec, bctl, operations — cannot answer one). " +
        "Pass the value another way: a parameter, an environment variable, or `bctl secret run`.";

    /// <summary>
    /// Installs <paramref name="handler"/> as the answerer for one command's turn; disposing ends it. A null handler
    /// says the caller cannot answer, so prompts fail at once. <paramref name="token"/> is the turn's own: when the
    /// command is cancelled, an open prompt ends with it. <paramref name="showLine"/> gets each line written to the host
    /// alone.
    /// </summary>
    public IDisposable Begin(IConsolePromptHandler? handler, CancellationToken token, Action<string>? showLine = null)
    {
        var turn = new Turn(handler, token, showLine) { Owner = this };
        Volatile.Write(ref _turn, turn);
        return turn;
    }

    /// <summary>Whether the running turn has someone to answer a prompt.</summary>
    public bool CanPrompt => Volatile.Read(ref _turn)?.Handler is not null;

    private ConsolePromptAnswer Ask(ConsolePromptRequest request)
    {
        var turn = Volatile.Read(ref _turn);
        if (turn?.Handler is not { } handler)
            throw new HostException(NoAnswererMessage, null, "BeagleTermNoPromptAnswerer", ErrorCategory.NotImplemented);
        turn.Token.ThrowIfCancellationRequestedAsStop();
        try
        {
            return handler.AskAsync(request, turn.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // A console's Ctrl+C at a prompt: the pipeline stops. The command's own cancellation is what reports it.
            throw new PipelineStoppedException();
        }
    }

    // ---- reads ----------------------------------------------------------------------------------------------

    public override string ReadLine()
    {
        var answer = Ask(new ConsolePromptRequest(ConsolePromptKind.Fields, null, null, [new ConsolePromptField("", "")]));
        return answer.Values.GetValueOrDefault("") ?? "";
    }

    public override SecureString ReadLineAsSecureString()
    {
        var answer = Ask(new ConsolePromptRequest(ConsolePromptKind.Fields, null, null,
            [new ConsolePromptField("", "", Secure: true)]));
        return ToSecure(answer.Values.GetValueOrDefault(""));
    }

    public override Dictionary<string, PSObject> Prompt(string caption, string message, Collection<FieldDescription> descriptions)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        var result = new Dictionary<string, PSObject>(StringComparer.OrdinalIgnoreCase);
        var fields = new List<ConsolePromptField>();
        // A credential-typed field is its own prompt, as the console host asks it: user, then password.
        var credentialFields = new List<FieldDescription>();
        foreach (var d in descriptions)
        {
            if (IsType(d, typeof(PSCredential))) { credentialFields.Add(d); continue; }
            fields.Add(new ConsolePromptField(
                d.Name,
                string.IsNullOrEmpty(d.Label) ? d.Name : d.Label,
                Secure: IsType(d, typeof(SecureString)),
                HelpMessage: string.IsNullOrEmpty(d.HelpMessage) ? null : d.HelpMessage,
                DefaultValue: d.DefaultValue?.ToString(),
                IsList: IsList(d)));
        }

        if (fields.Count > 0)
        {
            var answer = Ask(new ConsolePromptRequest(ConsolePromptKind.Fields, NullIfEmpty(caption), NullIfEmpty(message), fields));
            foreach (var f in fields)
            {
                var value = answer.Values.GetValueOrDefault(f.Name) ?? "";
                result[f.Name] = f.Secure
                    ? new PSObject(ToSecure(value))
                    : f.IsList
                        ? new PSObject(value.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .Select(v => v.TrimEnd('\r')).Where(v => v.Length > 0).ToArray())
                        : new PSObject(value);
            }
        }
        foreach (var d in credentialFields)
            result[d.Name] = new PSObject(PromptForCredential(caption, message, d.DefaultValue?.ToString() ?? "", ""));
        return result;
    }

    public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName)
        => PromptForCredential(caption, message, userName, targetName, PSCredentialTypes.Default, PSCredentialUIOptions.Default);

    public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName,
        PSCredentialTypes allowedCredentialTypes, PSCredentialUIOptions options)
    {
        var answer = Ask(new ConsolePromptRequest(ConsolePromptKind.Credential,
            NullIfEmpty(caption) ?? "PowerShell credential request",
            NullIfEmpty(message) ?? "Enter your credentials.",
            [
                new ConsolePromptField(CredentialUserField, "User", DefaultValue: NullIfEmpty(userName)),
                new ConsolePromptField(CredentialPasswordField, "Password", Secure: true),
            ]));
        var user = answer.Values.GetValueOrDefault(CredentialUserField);
        if (string.IsNullOrWhiteSpace(user)) user = userName;
        if (string.IsNullOrWhiteSpace(user))
            throw new HostException("A user name is required.", null, "BeagleTermCredentialNoUser", ErrorCategory.InvalidArgument);
        return new PSCredential(user, ToSecure(answer.Values.GetValueOrDefault(CredentialPasswordField)));
    }

    /// <summary>The answer keys of a credential prompt.</summary>
    public const string CredentialUserField = "user";
    public const string CredentialPasswordField = "password";

    public override int PromptForChoice(string caption, string message, Collection<ChoiceDescription> choices, int defaultChoice)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var answer = Ask(ChoiceRequest(caption, message, choices, defaultChoice >= 0 ? [defaultChoice] : [], multiple: false));
        var picked = answer.Choices is { Count: > 0 } c ? c[0] : defaultChoice;
        if (picked < 0 || picked >= choices.Count)
            throw new HostException("The answer is not one of the choices.", null, "BeagleTermChoiceOutOfRange", ErrorCategory.InvalidArgument);
        return picked;
    }

    public Collection<int> PromptForChoice(string caption, string message, Collection<ChoiceDescription> choices, IEnumerable<int> defaultChoices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var defaults = defaultChoices?.ToArray() ?? [];
        var answer = Ask(ChoiceRequest(caption, message, choices, defaults, multiple: true));
        var picked = answer.Choices ?? defaults;
        if (picked.Any(i => i < 0 || i >= choices.Count))
            throw new HostException("The answer is not one of the choices.", null, "BeagleTermChoiceOutOfRange", ErrorCategory.InvalidArgument);
        return new Collection<int>(picked.Distinct().ToList());
    }

    private static ConsolePromptRequest ChoiceRequest(string caption, string message, Collection<ChoiceDescription> choices,
        IReadOnlyList<int> defaults, bool multiple) =>
        new(ConsolePromptKind.Choice, NullIfEmpty(caption), NullIfEmpty(message), [],
            choices.Select(c => new ConsolePromptChoice(c.Label, NullIfEmpty(c.HelpMessage))).ToArray(),
            defaults, multiple);

    // ---- writes: the pipeline's streams carry the output, and the host shows what they do not (see BeagleHost) ----

    public override PSHostRawUserInterface RawUI => null!;
    public override void Write(string value) => IsOnStream(value);
    public override void Write(ConsoleColor foregroundColor, ConsoleColor backgroundColor, string value) => IsOnStream(value);

    /// <summary>
    /// Shows a line that is on no stream: what <c>-WhatIf</c> would do is written here and nowhere else. A line of
    /// <c>Write-Host</c> or <c>Write-Information</c> comes here too, right after its record went to the stream
    /// (<see cref="WriteInformation"/>), and is not shown again.
    /// </summary>
    public override void WriteLine(string value)
    {
        if (!IsOnStream(value)) Volatile.Read(ref _turn)?.ShowLine?.Invoke(value);
    }

    public override void WriteInformation(InformationRecord record)
    {
        if (Volatile.Read(ref _turn) is { } turn) turn.OnStream = record.ToString();
    }

    /// <summary>Whether this is the repeat of the record just written. A record is repeated once at most.</summary>
    private bool IsOnStream(string value) =>
        Volatile.Read(ref _turn) is { } turn && Interlocked.Exchange(ref turn.OnStream, null) == value;

    public override void WriteErrorLine(string value) { }
    public override void WriteDebugLine(string message) { }
    public override void WriteProgress(long sourceId, ProgressRecord record) { }
    public override void WriteVerboseLine(string message) { }
    public override void WriteWarningLine(string message) { }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static bool IsType(FieldDescription d, Type type) =>
        string.Equals(d.ParameterTypeFullName, type.FullName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(d.ParameterTypeName, type.Name, StringComparison.OrdinalIgnoreCase);

    private static bool IsList(FieldDescription d) =>
        (d.ParameterTypeFullName ?? d.ParameterTypeName ?? "").EndsWith("[]", StringComparison.Ordinal);

    /// <summary>The plaintext's only conversion: into a read-only <see cref="SecureString"/>.</summary>
    private static SecureString ToSecure(string? plain)
    {
        var secure = new SecureString();
        if (plain is not null)
            foreach (var ch in plain) secure.AppendChar(ch);
        secure.MakeReadOnly();
        return secure;
    }
}

internal static class CancellationTokenStopExtensions
{
    /// <summary>A turn already cancelled stops the pipeline rather than asking.</summary>
    public static void ThrowIfCancellationRequestedAsStop(this CancellationToken token)
    {
        if (token.IsCancellationRequested) throw new PipelineStoppedException();
    }
}
