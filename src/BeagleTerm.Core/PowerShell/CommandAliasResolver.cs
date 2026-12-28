using SmaLang = System.Management.Automation.Language;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Resolves command names to determine PTY vs PS SDK routing.
/// Uses runspace Get-Command as the source of truth. The only static knowledge
/// is PowerShell syntax patterns (Verb-Noun, keywords, $variables) and the
/// alias→cmdlet map used by OutputTypeRegistry for static lookups.
/// </summary>
public static class CommandAliasResolver
{
    /// <summary>
    /// Maps known aliases to their canonical cmdlet/function names.
    /// Used by OutputTypeRegistry and PipelineContextAnalyzer for static lookups.
    /// Includes ps-bash aliases (ls, grep, find, etc.) which route through PS SDK
    /// for rich typed object output.
    /// </summary>
    private static readonly Dictionary<string, string> AliasToCmdlet = new(StringComparer.OrdinalIgnoreCase)
    {
        // PowerShell built-in aliases
        ["?"] = "Where-Object", ["where"] = "Where-Object",
        ["%"] = "ForEach-Object", ["foreach"] = "ForEach-Object",
        ["select"] = "Select-Object",
        ["ft"] = "Format-Table", ["fl"] = "Format-List", ["fw"] = "Format-Wide",
        ["gm"] = "Get-Member", ["measure"] = "Measure-Object", ["group"] = "Group-Object",
        ["gc"] = "Get-Content", ["gci"] = "Get-ChildItem",
        ["gps"] = "Get-Process", ["gsv"] = "Get-Service",
        ["gcm"] = "Get-Command", ["gmo"] = "Get-Module",
        ["oh"] = "Out-Host", ["ogv"] = "Out-GridView",
        ["sc"] = "Set-Content", ["sl"] = "Set-Location",
        ["cd"] = "Set-Location", ["chdir"] = "Set-Location",
        ["saps"] = "Start-Process", ["spps"] = "Stop-Process",
        ["iex"] = "Invoke-Expression",
        ["iwr"] = "Invoke-WebRequest", ["irm"] = "Invoke-RestMethod",
        ["dir"] = "Get-ChildItem",
        ["clear"] = "Clear-Host", ["man"] = "Get-Help",
        ["wget"] = "Invoke-WebRequest", ["curl"] = "Invoke-WebRequest",
        ["kill"] = "Stop-Process",
        // ps-bash commands — bash-compatible syntax with typed object output
        ["ls"] = "Invoke-BashLs", ["ll"] = "Invoke-BashLs",
        ["cat"] = "Invoke-BashCat",
        ["grep"] = "Invoke-BashGrep", ["rg"] = "Invoke-BashRg",
        ["find"] = "Invoke-BashFind",
        ["sort"] = "Invoke-BashSort",
        ["head"] = "Invoke-BashHead", ["tail"] = "Invoke-BashTail",
        ["wc"] = "Invoke-BashWc",
        ["ps"] = "Invoke-BashPs",
        ["echo"] = "Invoke-BashEcho", ["printf"] = "Invoke-BashPrintf",
        ["sed"] = "Invoke-BashSed", ["awk"] = "Invoke-BashAwk",
        ["cut"] = "Invoke-BashCut", ["tr"] = "Invoke-BashTr",
        ["uniq"] = "Invoke-BashUniq", ["rev"] = "Invoke-BashRev", ["nl"] = "Invoke-BashNl",
        ["diff"] = "Invoke-BashDiff", ["comm"] = "Invoke-BashComm",
        ["column"] = "Invoke-BashColumn", ["join"] = "Invoke-BashJoin", ["paste"] = "Invoke-BashPaste",
        ["tee"] = "Invoke-BashTee", ["xargs"] = "Invoke-BashXargs",
        ["jq"] = "Invoke-BashJq", ["yq"] = "Invoke-BashYq", ["xan"] = "Invoke-BashXan",
        ["cp"] = "Invoke-BashCp", ["mv"] = "Invoke-BashMv",
        ["rm"] = "Invoke-BashRm", ["rmdir"] = "Invoke-BashRmdir",
        ["mkdir"] = "Invoke-BashMkdir", ["touch"] = "Invoke-BashTouch", ["ln"] = "Invoke-BashLn",
        ["stat"] = "Invoke-BashStat", ["du"] = "Invoke-BashDu", ["tree"] = "Invoke-BashTree",
        ["pwd"] = "Invoke-BashPwd",
        ["date"] = "Invoke-BashDate", ["seq"] = "Invoke-BashSeq", ["expr"] = "Invoke-BashExpr",
        ["env"] = "Invoke-BashEnv", ["basename"] = "Invoke-BashBasename", ["dirname"] = "Invoke-BashDirname",
        ["hostname"] = "Invoke-BashHostname", ["whoami"] = "Invoke-BashWhoami",
        ["fold"] = "Invoke-BashFold", ["expand"] = "Invoke-BashExpand", ["unexpand"] = "Invoke-BashUnexpand",
        ["strings"] = "Invoke-BashStrings", ["split"] = "Invoke-BashSplit", ["tac"] = "Invoke-BashTac",
        ["base64"] = "Invoke-BashBase64",
        ["md5sum"] = "Invoke-BashMd5sum", ["sha1sum"] = "Invoke-BashSha1sum", ["sha256sum"] = "Invoke-BashSha256sum",
        ["file"] = "Invoke-BashFile",
        ["gzip"] = "Invoke-BashGzip", ["tar"] = "Invoke-BashTar",
        ["sleep"] = "Invoke-BashSleep", ["time"] = "Invoke-BashTime",
        ["which"] = "Invoke-BashWhich",
    };

    /// <summary>
    /// Resolves a command name to its canonical cmdlet name.
    /// Falls back to the original name if not a known alias.
    /// </summary>
    public static string Resolve(string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName))
            return commandName;

        return AliasToCmdlet.TryGetValue(commandName, out var cmdlet) ? cmdlet : commandName;
    }

    /// <summary>
    /// Checks if a command name is a known PS alias (exists in AliasToCmdlet).
    /// </summary>
    public static bool IsKnownAlias(string commandName)
    {
        return AliasToCmdlet.ContainsKey(commandName);
    }

    /// <summary>
    /// PowerShell language keywords that must always go through PS SDK.
    /// These are not commands and Get-Command may find shadowing native binaries.
    /// </summary>
    private static readonly HashSet<string> PowerShellKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "throw", "return", "break", "continue", "exit",
        "if", "else", "elseif", "switch", "while", "do", "for", "foreach",
        "try", "catch", "finally", "trap",
        "function", "filter", "class", "enum", "using", "param",
        "begin", "process", "end", "clean",
    };

    /// <summary>
    /// PowerShell approved verb prefixes — any Verb-Noun command with one of these verbs
    /// is virtually certain to be a PS cmdlet, not a native executable.
    /// </summary>
    private static readonly HashSet<string> ApprovedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Add", "Clear", "Close", "Copy", "Enter", "Exit", "Find", "Format",
        "Get", "Hide", "Join", "Lock", "Move", "New", "Open", "Optimize",
        "Pop", "Push", "Redo", "Remove", "Rename", "Reset", "Resize",
        "Search", "Select", "Set", "Show", "Skip", "Split", "Step", "Switch",
        "Undo", "Unlock", "Watch", "Connect", "Disconnect", "Read", "Receive",
        "Send", "Write", "Backup", "Checkpoint", "Compare", "Compress",
        "Convert", "ConvertFrom", "ConvertTo", "Dismount", "Edit", "Expand",
        "Export", "Group", "Import", "Initialize", "Limit", "Merge", "Mount",
        "Out", "Publish", "Restore", "Save", "Sync", "Uninstall", "Unpublish",
        "Update", "Approve", "Assert", "Complete", "Confirm", "Deny",
        "Disable", "Enable", "Install", "Invoke", "Register", "Request",
        "Restart", "Resume", "Start", "Stop", "Submit", "Suspend",
        "Unregister", "Wait", "Debug", "Measure", "Ping", "Repair",
        "Resolve", "Test", "Trace", "Block", "Grant", "Protect", "Revoke",
        "Unblock", "Unprotect", "Use", "ForEach", "Sort", "Tee", "Where",
    };

    /// <summary>
    /// Shell binaries that, when invoked with <c>-c</c>, run a one-shot command
    /// and exit immediately. These should NOT route to PTY.
    /// </summary>
    private static readonly HashSet<string> ShellBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "zsh", "fish", "dash", "ksh", "tcsh", "csh",
    };

    /// <summary>
    /// Returns true if the segment invokes a shell with -c (non-interactive one-shot).
    /// Handles combined flags like -lc, -lic as well as standalone -c.
    /// </summary>
    private static bool IsNonInteractiveShellInvocation(string trimmedSegment, string token)
    {
        var name = Path.GetFileNameWithoutExtension(token);
        if (!ShellBinaries.Contains(name))
            return false;

        var args = trimmedSegment.AsSpan(token.Length).TrimStart();
        if (args.IsEmpty) return false;

        // Scan flag arguments for -c or combined flags ending with c (e.g. -lc, -lic)
        foreach (var part in args.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "-c") return true;
            if (part.Length >= 2 && part[0] == '-' && part[1] != '-' && part[^1] == 'c')
                return true;
            if (part[0] != '-') break; // first non-flag arg — stop scanning
        }

        return false;
    }

    /// <summary>
    /// A shell started for interactive use — bare <c>bash</c>, <c>bash -l</c>, <c>zsh -i</c>: a
    /// shell binary followed by flags only, none of them a <c>-c</c> one-shot. A non-flag operand
    /// (<c>bash script.sh</c>) runs a script, not a session, and is not one.
    /// </summary>
    private static bool IsInteractiveShellInvocation(string trimmedSegment, string token)
    {
        if (!ShellBinaries.Contains(Path.GetFileNameWithoutExtension(token)))
            return false;
        if (IsNonInteractiveShellInvocation(trimmedSegment, token))
            return false;
        foreach (var part in trimmedSegment[token.Length..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part[0] != '-') return false;
        }
        return true;
    }

    /// <summary>
    /// An interactive shell invocation (<see cref="IsInteractiveShellInvocation"/>) whose name the
    /// session resolves to something other than the shell, while the host does have the real one.
    ///
    /// <para>
    /// ps-bash shadows the shell names with its own <c>bash</c> — <c>Invoke-BashBash</c>, a nested
    /// non-interactive transpile that serves <c>bash -c</c> and <c>bash file</c> — so Get-Command
    /// answers with that, and a bare <c>bash</c> ran in the session: on a WSL or SSH host it failed
    /// outright ("bash: ps-bash executable not found", the remote has no ps-bash executable), and
    /// nowhere could it be the interactive shell that was asked for. When the host has the real
    /// shell, an interactive invocation of it gets a terminal, exactly as an unshadowed
    /// application does; script and <c>-c</c> invocations keep what the session resolves.
    /// </para>
    /// </summary>
    private static bool IsShadowedInteractiveShell(
        string trimmedSegment, string token, System.Management.Automation.Runspaces.Runspace runspace)
    {
        if (!IsInteractiveShellInvocation(trimmedSegment, token))
            return false;
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddCommand("Get-Command")
          .AddParameter("Name", token)
          .AddParameter("CommandType", System.Management.Automation.CommandTypes.Application)
          .AddParameter("ErrorAction", "SilentlyContinue");
        return ps.Invoke().Count > 0;
    }

    /// <summary>
    /// Detects tokens that are PowerShell syntax (not command names).
    /// These should always route to PS SDK, never to PTY or Get-Command.
    /// </summary>
    private static bool IsPowerShellSyntax(string token)
    {
        if (token.Length == 0) return false;
        return token[0] switch
        {
            '$' => true,    // Variables: $env:PATH, $_, $PSVersionTable
            '[' => true,    // Type casts/attributes: [PSCustomObject]@{...}, [int]
            '@' => true,    // Hash/array literals: @{...}, @(...)
            '(' => true,    // Subexpressions: (Get-Date)
            '{' => true,    // Script blocks: { param() ... }
            '"' => true,    // Strings: "hello"
            '\'' => true,   // Strings: 'hello'
            '&' => true,    // Call operator: & { ... }
            '.' => true,    // Dot-sourcing: . ./script.ps1
            _ => char.IsDigit(token[0]),  // Numeric literals: 42, 3.14
        };
    }

    /// <summary>A bash builtin by ps-bash's own list (the one <c>type</c> answers "shell builtin" from).</summary>
    public static bool IsShellBuiltin(string token) => PsBash.Core.Parser.BashBuiltins.Names.Contains(token);

    /// <summary>
    /// A line that is one simple command made only of <c>NAME=value</c> words — <c>VAR=x</c>,
    /// <c>A="a b" B='c d'</c>, <c>P=/x:$PATH</c> — which in bash sets variables and runs nothing.
    /// <c>X=1 vim</c> is not one: it runs vim. Read with the PowerShell parser, which keeps a quoted
    /// or <c>$( )</c> value inside its word, as <see cref="IsCompoundCommandLine"/> does.
    /// </summary>
    public static bool IsAssignmentOnly(string command)
    {
        var trimmed = command.Trim();
        if (!EnvAssignment.IsMatch(trimmed)) return false;
        var ast = SmaLang.Parser.ParseInput(trimmed, out _, out var errors);
        if (errors.Length > 0 || ast.EndBlock?.Statements is not { Count: 1 } statements) return false;
        if (statements[0] is not SmaLang.PipelineAst { PipelineElements: { Count: 1 } elements }
            || elements[0] is not SmaLang.CommandAst { Redirections.Count: 0 } cmd) return false;
        return cmd.CommandElements.All(e => EnvAssignment.IsMatch(e.Extent.Text));
    }

    /// <summary>Whether the line's first word is a <c>NAME=value</c> assignment (bash syntax PowerShell has no reading of).</summary>
    public static bool StartsWithAssignment(string command) => EnvAssignment.IsMatch(command.TrimStart());

    private static bool IsPowerShellCmdletName(string token)
    {
        var dashIdx = token.IndexOf('-');
        if (dashIdx <= 0 || dashIdx >= token.Length - 1) return false;
        var verb = token[..dashIdx];
        var noun = token[(dashIdx + 1)..];
        return ApprovedVerbs.Contains(verb) && noun.Length > 0 && noun.All(char.IsLetterOrDigit);
    }

    /// <summary>
    /// Fast-path: determines PTY recommendation without a runspace.
    /// Only recognizes obvious PS patterns (Verb-Noun, $variables, keywords, known aliases).
    /// Returns true (PTY), false (PS SDK), or null (need Get-Command).
    /// </summary>
    public static bool? TryResolveWithoutRunspace(string command)
    {
        if (IsCompoundCommandLine(command)) return false;

        var segments = command.Split(['|', '\n', '\r']);

        foreach (var segment in segments)
        {
            var trimmed = segment.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            var spaceIdx = trimmed.IndexOfAny([' ', '\t', '\n', '\r', ';']);
            var token = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed.TrimEnd(';');

            if (IsPowerShellSyntax(token)) continue;
            if (PowerShellKeywords.Contains(token)) continue;
            if (AliasToCmdlet.ContainsKey(token)) continue;
            if (IsPowerShellCmdletName(token)) continue;
            // `VAR=x` sets a variable in the session; there is no program to give a terminal.
            if (IsAssignmentOnly(trimmed)) continue;

            // Shell -c "..." is a one-shot command, not a TUI — route to PS SDK
            if (IsNonInteractiveShellInvocation(trimmed, token)) continue;

            // Unknown command — need Get-Command to determine
            return null;
        }

        // All segments were recognized as PS-native
        return false;
    }

    /// <summary>
    /// A command line a PTY cannot run: more than one command — a pipeline, <c>;</c>,
    /// <c>&amp;&amp;</c>/<c>||</c>, a line break, <c>&amp;</c> — or a redirection. Such a line
    /// always runs in the PowerShell session, whatever its segments are.
    ///
    /// <para>
    /// A PTY execs one program with argv; nothing on that path is a shell. Routing a pipeline
    /// to it because one segment was native (the old per-segment rule) handed the whole line
    /// over as arguments: <c>echo piped-payload | node cli.js --print</c> became
    /// <c>C:\Users\…\echo "piped-payload" "|" "node" …</c>, "could not start terminal process",
    /// and <c>git log | Select-Object -First 3</c> ran git with <c>|</c> as an argument. The
    /// session runs a pipeline properly, and its native stages get a stdin that reaches EOF.
    /// A TUI at the end of a pipeline (<c>git log | less</c>) gets no terminal there — it never
    /// got one: it got a failed spawn.
    /// </para>
    /// <para>
    /// Decided by the PowerShell tokenizer, never by searching the text: a quoted <c>;</c> or
    /// <c>|</c> is an argument, and <c>claude "fix it; then test"</c> is one TUI invocation that
    /// must keep its terminal. Bash-mode lines quote the same way for these operators.
    /// </para>
    /// </summary>
    public static bool IsCompoundCommandLine(string command)
    {
        SmaLang.Parser.ParseInput(command.Trim(), out var tokens, out _);
        foreach (var token in tokens)
        {
            if (token is SmaLang.RedirectionToken) return true;
            switch (token.Kind)
            {
                case SmaLang.TokenKind.Pipe:
                case SmaLang.TokenKind.Semi:
                case SmaLang.TokenKind.NewLine:
                case SmaLang.TokenKind.AndAnd:
                case SmaLang.TokenKind.OrOr:
                case SmaLang.TokenKind.Ampersand:
                    return true;
            }
        }
        return false;
    }

    private static readonly HashSet<string> ClearCommands = new(StringComparer.OrdinalIgnoreCase) { "clear", "cls", "clear-host" };

    /// <summary>
    /// Whether <paramref name="command"/> is exactly a screen clear — <c>clear</c>, <c>cls</c>,
    /// <c>Clear-Host</c>, nothing else on the line. Clearing is a VIEW action, never run in the
    /// session's runspace: Clear-Host throws on a host with no console, and the screen to clear is the client's.
    /// </summary>
    public static bool IsClearCommand(string command) => ClearCommands.Contains(command.Trim());

    /// <summary>
    /// PTY routing decision plus, when the typed command was an alias or a thin wrapper
    /// function, the command line it actually expands to.
    ///
    /// The expansion matters because a PTY spawns an executable directly — there is no shell
    /// to expand aliases. Routing `cdsp` to a PTY but still spawning the token "cdsp" just
    /// trades one failure for another ("could not start terminal process"); the terminal has
    /// to launch what the alias resolves to.
    /// </summary>
    /// <para>
    /// <see cref="Argv"/> is what the terminal is to start, word-expanded on this host (see
    /// <see cref="BashWordExpansion"/>); null when the decision was made without a
    /// <see cref="LaunchContext"/> or the line needs a shell to expand.
    /// </para>
    public readonly record struct PtyRoutingDecision(bool UsePty, string? ExpandedCommand, IReadOnlyList<string>? Argv = null);

    /// <summary>
    /// Routing decision for <paramref name="command"/>, resolving aliases and thin wrapper
    /// functions to the command they ultimately invoke.
    /// </summary>
    public static PtyRoutingDecision ResolveForPty(
        string command, System.Management.Automation.Runspaces.Runspace runspace, LaunchContext? ctx = null)
    {
        var decision = RouteForPty(command, runspace, ctx);
        if (!decision.UsePty || ctx is null || decision.Argv is not null) return decision;
        return decision with { Argv = BashWordExpansion.ExpandLine(decision.ExpandedCommand ?? command.Trim(), ctx) };
    }

    /// <summary>
    /// What <paramref name="command"/> starts when a terminal runs it, whatever the routing would say
    /// — <c>/x</c>, <c>/tile</c> and <c>/task</c> open a terminal because the user asked for one. The
    /// same expansion the prompt's own PTY route applies: a shell alias, then a PowerShell alias or
    /// thin wrapper function, then bash word expansion. Without a runspace (one busy with a running
    /// command) only the word expansion is done. Null when the line is not one simple command or
    /// needs a shell.
    /// </summary>
    public static IReadOnlyList<string>? ResolveLaunch(
        string command, System.Management.Automation.Runspaces.Runspace? runspace, LaunchContext ctx)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0) return null;
        if (runspace is not null)
        {
            if (BashAliasExpansion.TryExpand(trimmed, runspace, ctx) is { } aliased)
                return BashAliasExpansion.ToArgv(aliased);

            var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
            var token = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
            var userArgs = spaceIdx > 0 ? trimmed[spaceIdx..].Trim() : "";
            if (!IsPowerShellSyntax(token) && !PowerShellKeywords.Contains(token)
                && FindCommand(token, runspace) is { Count: > 0 } found
                && found[0].BaseObject is System.Management.Automation.CommandInfo info
                && ExpandCommand(info, userArgs, runspace) is { } expanded)
                return BashWordExpansion.ExpandLine(expanded, ctx);
            if (ExeAliasLine(token, userArgs, runspace) is { } exeAlias)
                return BashWordExpansion.ExpandLine(exeAlias, ctx);
        }
        return BashWordExpansion.ExpandLine(trimmed, ctx);
    }

    private static PtyRoutingDecision RouteForPty(
        string command, System.Management.Automation.Runspaces.Runspace runspace, LaunchContext? ctx)
    {
        var trimmed = command.Trim();

        // Pipelines and multi-statement input run in the session: a PTY cannot run them.
        if (trimmed.Length == 0 || IsCompoundCommandLine(trimmed))
            return new PtyRoutingDecision(false, null);

        // A shell alias is bash text the shell owns: expand it with bash's rules and decide on the program
        // it really runs. (The function ps-bash registers for an alias is a generic trampoline that names
        // no program, so nothing about the target can be read from it.)
        // With a context, an alias whose arguments need expanding (`cdsp ~/notes`) is still an alias;
        // literal-only matching refused it and the line ran in the session, with no terminal. A line
        // word expansion cannot handle (`cdsp $(pwd)`) is decided as it always was.
        var expandedAlias = ctx is null ? null : BashAliasExpansion.TryExpand(trimmed, runspace, ctx);
        if ((expandedAlias ?? BashAliasExpansion.TryExpand(trimmed, runspace)) is { } aliased)
        {
            var decided = DecideForExpandedAlias(aliased, runspace);
            return decided.UsePty && expandedAlias is not null
                ? decided with { Argv = BashAliasExpansion.ToArgv(expandedAlias.Value) }
                : decided;
        }

        // A single simple invocation — the common case. ONE Get-Command of its head serves both
        // the routing decision and the expansion. They used to be two lookups of the same name,
        // and a Get-Command for an application searches PATH, on the session's runspace, before
        // the command can start. Same rules as ShouldUsePty's per-segment loop.
        var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        var token = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
        var userArgs = spaceIdx > 0 ? trimmed[spaceIdx..].Trim() : "";

        if (IsPowerShellSyntax(token) || PowerShellKeywords.Contains(token))
            return new PtyRoutingDecision(false, null);

        // A bash builtin (`export`, `readonly`, `declare`, `exit` …) or a line of nothing but
        // assignments (`VAR=x`) changes the SESSION, and only the session can run it. ps-bash
        // implements most builtins in the transpiler, not as commands, so Get-Command finds no
        // `export` and the line used to be handed to a terminal as a program: "'export' was not
        // found on the host's PATH", and nothing was set. After the alias check, as in bash, where
        // an alias outranks a builtin.
        if (IsShellBuiltin(token) || IsAssignmentOnly(trimmed))
            return new PtyRoutingDecision(false, null);

        var found = FindCommand(token, runspace);
        // Not found by Get-Command — route to PTY: the shell has its own PATH. Nothing to expand, unless it is a
        // Windows script's `curl.exe` on a host whose curl has no .exe (NativeExeAliases): the terminal runs curl.
        if (found.Count == 0) return new PtyRoutingDecision(true, ExeAliasLine(token, userArgs, runspace));
        if (found[0].BaseObject is not System.Management.Automation.CommandInfo info)
            return new PtyRoutingDecision(false, null);

        var underlying = ResolveToUnderlyingCommand(info, runspace);
        var runsNative = underlying.CommandType is System.Management.Automation.CommandTypes.Application
            or System.Management.Automation.CommandTypes.ExternalScript;
        if (!runsNative)
        {
            // A shadowed interactive shell still gets its terminal; see IsShadowedInteractiveShell.
            return IsShadowedInteractiveShell(trimmed, token, runspace)
                ? new PtyRoutingDecision(true, null)
                : new PtyRoutingDecision(false, null);
        }
        if (IsNonInteractiveShellInvocation(trimmed, token))
            return new PtyRoutingDecision(false, null);

        return new PtyRoutingDecision(true, ExpandCommand(info, userArgs, runspace));
    }

    /// <summary>
    /// Expands a single simple invocation whose head (<paramref name="info"/>, already looked
    /// up) is an alias/wrapper function into the underlying command line, preserving both the
    /// flags the wrapper pins on and the arguments the user typed. Returns null when there is
    /// nothing to expand (already a concrete command, or anything not safely rewritable).
    /// </summary>
    private static string? ExpandCommand(
        System.Management.Automation.CommandInfo? info, string userArgs,
        System.Management.Automation.Runspaces.Runspace runspace)
    {
        if (info is null) return null;

        // Already concrete — nothing to rewrite.
        if (info.CommandType is System.Management.Automation.CommandTypes.Application
            or System.Management.Automation.CommandTypes.ExternalScript)
        {
            return null;
        }

        var pinnedArgs = "";
        var pinnedEnv = "";
        // The program as the innermost wrapper names it. A wrapper that names it by path
        // (`& '/opt/agent/claude' @args`) means THAT file: the command's Name is only its file name,
        // and spawning the bare name ran whatever PATH found under it, or nothing.
        string? namedAs = null;
        for (var depth = 0; depth < 8 && info is not null; depth++)
        {
            switch (info)
            {
                case System.Management.Automation.AliasInfo alias:
                    // Set-Alias cannot carry arguments, so only the head changes.
                    namedAs = alias.Definition;
                    info = alias.ResolvedCommand ?? LookupCommand(alias.Definition, runspace);
                    continue;

                case System.Management.Automation.FunctionInfo fn:
                {
                    var (head, wrapperArgs, wrapperEnv) = ParseWrapperBody(fn.Definition);
                    // The inner wrapper sets its variables after the outer one did, so they win:
                    // env(1) applies assignments left to right.
                    if (wrapperEnv.Length > 0)
                        pinnedEnv = pinnedEnv.Length == 0 ? wrapperEnv : $"{pinnedEnv} {wrapperEnv}";
                    if (head is null ||
                        string.Equals(head, fn.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    // Flags the wrapper pins on come BEFORE the user's own arguments — the
                    // order the shell would have produced. Nested wrappers accumulate
                    // outermost-first for the same reason.
                    if (wrapperArgs.Length > 0)
                    {
                        pinnedArgs = pinnedArgs.Length == 0
                            ? wrapperArgs
                            : $"{wrapperArgs} {pinnedArgs}";
                    }

                    namedAs = head;
                    info = LookupCommand(head, runspace);
                    continue;
                }

                default:
                    goto done;
            }
        }

    done:
        if (info is null ||
            (info.CommandType is not System.Management.Automation.CommandTypes.Application
             and not System.Management.Automation.CommandTypes.ExternalScript))
        {
            return null;
        }

        // A PTY spawns an executable directly, so `VAR=1 cmd` has to go through env(1) to
        // reach the child; the alias's `VAR=1` prefix is otherwise silently dropped.
        // Bash text throughout (see ParseWrapperBody): the pinned words are already quoted, and
        // the user's own arguments were typed as bash.
        var parts = new List<string>();
        if (pinnedEnv.Length > 0) { parts.Add("env"); parts.Add(pinnedEnv); }
        parts.Add(BashAliasExpansion.Quote(
            namedAs is not null && namedAs.IndexOfAny(['/', '\\']) >= 0 ? namedAs : info.Name));
        if (pinnedArgs.Length > 0) parts.Add(pinnedArgs);
        if (userArgs.Length > 0) parts.Add(userArgs);
        return string.Join(' ', parts);
    }

    /// <summary>Terminal or session for an alias that expanded to one simple command: by what that command resolves to.</summary>
    private static PtyRoutingDecision DecideForExpandedAlias(
        BashAliasExpansion.SimpleInvocation inv, System.Management.Automation.Runspaces.Runspace runspace)
    {
        var line = BashAliasExpansion.ToCommandLine(inv);
        var head = inv.Argv[0];
        // The shell-invocation checks read the words AFTER the program, at head.Length into the
        // line they are given — so they get the line without its `env K=V` prefix. Given `line`,
        // `BT_X=1 sh --pinned` was read from "v BT_X=1 sh …", whose first word is no flag: a shell
        // that ps-bash also defines (sh, bash) went to the session instead of a terminal, and
        // `env K=V bash -c …` to a terminal instead of the session.
        var programLine = BashAliasExpansion.ToCommandLine(inv with { Env = [] });
        if (IsPowerShellSyntax(head) || PowerShellKeywords.Contains(head))
            return new PtyRoutingDecision(false, null);

        var found = FindCommand(head, runspace);
        // Not known to the session: the terminal's shell has its own PATH, same rule as an unaliased command.
        if (found.Count == 0) return new PtyRoutingDecision(true, line);
        if (found[0].BaseObject is not System.Management.Automation.CommandInfo info)
            return new PtyRoutingDecision(false, null);

        var underlying = ResolveToUnderlyingCommand(info, runspace);
        var runsNative = underlying.CommandType is System.Management.Automation.CommandTypes.Application
            or System.Management.Automation.CommandTypes.ExternalScript;
        if (!runsNative)
            return IsShadowedInteractiveShell(programLine, head, runspace)
                ? new PtyRoutingDecision(true, line)
                : new PtyRoutingDecision(false, null);
        return IsNonInteractiveShellInvocation(programLine, head)
            ? new PtyRoutingDecision(false, null)
            : new PtyRoutingDecision(true, line);
    }

    public static bool ShouldUsePty(string command, System.Management.Automation.Runspaces.Runspace runspace)
    {
        if (IsCompoundCommandLine(command)) return false;
        if (BashAliasExpansion.TryExpand(command.Trim(), runspace) is { } aliased)
            return DecideForExpandedAlias(aliased, runspace).UsePty;

        var segments = command.Split(['|', '\n', '\r']);

        foreach (var segment in segments)
        {
            var trimmed = segment.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            var spaceIdx = trimmed.IndexOfAny([' ', '\t', '\n', '\r', ';']);
            var token = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed.TrimEnd(';');

            if (IsPowerShellSyntax(token))
                continue;

            if (PowerShellKeywords.Contains(token))
                continue;

            // Ask the runspace — aliases, functions, cmdlets, and applications
            // are all registered here (including our injected native aliases).
            var result = FindCommand(token, runspace);
            if (result.Count == 0)
            {
                // Command not found by Get-Command — route to PTY.
                // The shell has its own PATH and can handle native executables
                // that the PS runspace doesn't know about.
                return true;
            }

            var cmdInfo = result[0].BaseObject as System.Management.Automation.CommandInfo;
            if (cmdInfo == null)
                continue;

            // Follow aliases/functions to what they ACTUALLY run before deciding.
            //
            // Classifying the typed token alone sent every user alias down the PS SDK path:
            // `claude` is an Application and got a PTY, but an alias for it
            // (`cdsp` = `claude --dangerously-skip-permissions`) resolved to Alias/Function
            // and did not — so the CLI ran with no TTY, and a TUI that needs one either
            // failed outright or demanded a non-interactive flag (`--print`).
            cmdInfo = ResolveToUnderlyingCommand(cmdInfo, runspace);

            // Application or ExternalScript → PTY (unless it's a shell -c one-shot)
            if (cmdInfo.CommandType == System.Management.Automation.CommandTypes.Application ||
                cmdInfo.CommandType == System.Management.Automation.CommandTypes.ExternalScript)
            {
                if (IsNonInteractiveShellInvocation(trimmed, token))
                    continue; // one-shot shell command — stay in PS SDK
                return true;
            }

            // Cmdlet, Function, Script, Filter, Configuration → PS SDK — except a shadowed
            // interactive shell (IsShadowedInteractiveShell), which is a request for a terminal.
            if (IsShadowedInteractiveShell(trimmed, token, runspace))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Walks an alias (or a single-command wrapper function) to the command it ultimately
    /// invokes, so PTY routing is decided by what actually runs rather than by what the user
    /// happened to type. Returns <paramref name="info"/> unchanged when it is already a
    /// concrete command or cannot be resolved further.
    /// </summary>
    private static System.Management.Automation.CommandInfo ResolveToUnderlyingCommand(
        System.Management.Automation.CommandInfo info,
        System.Management.Automation.Runspaces.Runspace runspace)
    {
        // Depth-limited: alias chains can loop (a→b→a), and a wrapper function that calls
        // itself must not spin here.
        for (var depth = 0; depth < 8; depth++)
        {
            switch (info)
            {
                case System.Management.Automation.AliasInfo alias:
                    if (alias.ResolvedCommand is { } target)
                    {
                        info = target;
                        continue;
                    }
                    // Unresolved alias (target not loaded yet): fall back to its definition text.
                    if (LookupCommand(alias.Definition, runspace) is { } byName)
                    {
                        info = byName;
                        continue;
                    }
                    return info;

                case System.Management.Automation.FunctionInfo fn:
                    // A wrapper function — `function cdsp { claude --dangerously-skip-permissions }`
                    // — is the other common way users pin flags onto a CLI. Only follow the FIRST
                    // command in the body, and only when the body is a single simple invocation:
                    // anything richer is real PowerShell and belongs in the SDK path.
                    var firstToken = FirstCommandToken(fn.Definition);
                    if (firstToken is null) return info;
                    if (string.Equals(firstToken, fn.Name, StringComparison.OrdinalIgnoreCase))
                        return info; // self-recursive wrapper
                    if (LookupCommand(firstToken, runspace) is { } inner)
                    {
                        info = inner;
                        continue;
                    }
                    return info;

                default:
                    return info;
            }
        }

        return info;
    }

    private static System.Management.Automation.CommandInfo? LookupCommand(
        string? name, System.Management.Automation.Runspaces.Runspace runspace)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var result = FindCommand(name, runspace);
        return result.Count > 0
            ? result[0].BaseObject as System.Management.Automation.CommandInfo
            : null;
    }

    /// <summary>
    /// <paramref name="token"/>'s line as the program it stands for, when it is a <c>&lt;name&gt;.exe</c> this
    /// (non-Windows) host has no file for and the bare name is a native program here (<see cref="NativeExeAliases"/>):
    /// <c>curl.exe -o NUL …</c> → <c>curl -o /dev/null …</c>. Null when it is not one: the line is unchanged.
    /// </summary>
    private static string? ExeAliasLine(string token, string userArgs,
        System.Management.Automation.Runspaces.Runspace runspace)
    {
        if (NativeExeAliases.BareNameFor(token, OperatingSystem.IsWindows()) is not { } bare) return null;
        var found = FindCommand(bare, runspace);
        if (found.Count == 0 || found[0].BaseObject is not System.Management.Automation.ApplicationInfo) return null;
        var args = bare == "curl" ? CurlNulOutput.Replace(userArgs, "/dev/null") : userArgs;
        return args.Length > 0 ? bare + " " + args : bare;
    }

    /// <summary>An exact <c>NUL</c> argument after curl's <c>-o</c> / <c>--output</c>: see <see cref="NativeExeAliases.MapArguments"/>.</summary>
    private static readonly System.Text.RegularExpressions.Regex CurlNulOutput = new(
        @"(?<=(?:^|\s)(?:-o|--output)\s+)(?i:NUL)(?=\s|$)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary><c>Get-Command -Name <paramref name="name"/></c> on the runspace; empty when not found.</summary>
    private static System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject> FindCommand(
        string name, System.Management.Automation.Runspaces.Runspace runspace)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddCommand("Get-Command")
          .AddParameter("Name", name)
          .AddParameter("ErrorAction", "SilentlyContinue");
        return ps.Invoke();
    }

    /// <summary>
    /// What a wrapper function actually invokes: the command name it calls and the arguments
    /// it pins on. Returns nulls when the body is not a thin wrapper.
    /// </summary>
    /// <remarks>
    /// Parsed with the PowerShell parser rather than split on whitespace. The body is real
    /// PowerShell — quoting, line continuations, call operators, comments, param blocks — and
    /// a string heuristic mis-reads all of it. The AST also makes the "is this actually a thin
    /// wrapper?" question answerable instead of guessed: exactly one command, no parameters,
    /// no computed arguments.
    ///
    /// Deliberately conservative. Getting this wrong in the permissive direction sends genuine
    /// PowerShell to a PTY and costs the user their rich object output, so anything that is not
    /// obviously a single concrete invocation is left alone.
    /// </remarks>
    private static (string? Head, string PinnedArgs, string PinnedEnv) ParseWrapperBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, "", "");

        var ast = SmaLang.Parser.ParseInput(body, out _, out var errors);
        if (errors is { Length: > 0 }) return (null, "", "");

        // A param block means the wrapper transforms its input; expanding it would drop that.
        if (ast.Find(a => a is SmaLang.ParamBlockAst, searchNestedScriptBlocks: true) is not null)
            return (null, "", "");

        var commands = ast
            .FindAll(a => a is SmaLang.CommandAst, searchNestedScriptBlocks: true)
            .Cast<SmaLang.CommandAst>()
            .ToList();

        // Not exactly one invocation — a pipeline or multi-step function is real PowerShell.
        if (commands.Count != 1) return (null, "", "");

        var command = commands[0];

        // `{ report @args > out.txt }` writes a file: a terminal would show the output and write nothing.
        // Errors thrown away (`2>$null`) or merged (`2>&1`) lose nothing by being shown.
        if (command.Redirections.OfType<SmaLang.FileRedirectionAst>().Any(r =>
                r.FromStream != SmaLang.RedirectionStream.Error || !(r.Location.Extent.Text is "/dev/null" || r.Location.Extent.Text.Equals("$null", StringComparison.OrdinalIgnoreCase))))
            return (null, "", "");

        // ps-bash wraps `alias x='VAR=1 cmd'` as `& VAR=1 cmd @args`. PowerShell cannot run that
        // (VAR=1 is not a command), but it is the user's bash intent: leading NAME=value words are
        // an environment prefix for the command that follows.
        //
        // Everything returned is BASH text — ExpandCommand's line is read back by
        // BashWordExpansion.ExpandLine — built from the AST's own values. The element's source text
        // is PowerShell (`'it''s'`, backtick escapes), and re-reading it as bash turned
        // `'it''s'` into `its` and a backtick into a command substitution.
        var elements = command.CommandElements.ToList();
        var env = new List<string>();

        // `$env:NAME = 'value'` before the command is the PowerShell way to pin a variable for it.
        // Dropping it spawned the program without the variable the wrapper exists to set.
        foreach (var statement in ast.EndBlock?.Statements ?? [])
        {
            if (statement.Extent.StartOffset >= command.Extent.StartOffset) break;
            if (statement is SmaLang.AssignmentStatementAst
                {
                    Operator: SmaLang.TokenKind.Equals,
                    Left: SmaLang.VariableExpressionAst { VariablePath: { IsDriveQualified: true } path },
                } assignment
                && string.Equals(path.DriveName, "env", StringComparison.OrdinalIgnoreCase)
                && ConstantValue(assignment.Right) is { } pinnedValue)
            {
                var name = path.UserPath[(path.DriveName.Length + 1)..];
                if (!EnvAssignment.IsMatch(name + "=")) return (null, "", "");
                env.Add($"{name}={(pinnedValue.Length == 0 ? "" : BashAliasExpansion.Quote(pinnedValue))}");
            }
        }

        while (elements.Count > 1 && elements[0] is SmaLang.StringConstantExpressionAst
               {
                   StringConstantType: SmaLang.StringConstantType.BareWord
               } envWord
               && EnvAssignment.IsMatch(envWord.Extent.Text))
        {
            var eq = envWord.Value.IndexOf('=');
            var value = envWord.Value[(eq + 1)..];
            env.Add(envWord.Value[..(eq + 1)] + (value.Length == 0 ? "" : BashAliasExpansion.Quote(value)));
            elements.RemoveAt(0);
        }

        var head = env.Count > 0
            ? (elements[0] as SmaLang.StringConstantExpressionAst)?.Value
            : command.GetCommandName();
        if (string.IsNullOrEmpty(head)) return (null, "", "");
        if (IsPowerShellSyntax(head) || PowerShellKeywords.Contains(head)) return (null, "", "");

        var pinned = new List<string>();
        foreach (var element in elements.Skip(1))
        {
            var text = element.Extent.Text;

            // `@args` / `$args` forward the caller's arguments. Those are appended separately
            // from what the user actually typed, so passing the token through literally would
            // spawn a process with "@args" as an argument.
            if (text is "@args" or "$args") continue;

            // Any other variable or subexpression is computed at run time and cannot be
            // reproduced by a literal spawn.
            if (BashWordFor(element) is not { } word) return (null, "", "");
            pinned.Add(word);
        }

        return (head, string.Join(' ', pinned), string.Join(' ', env));
    }

    /// <summary>The string a statement is when it is exactly one constant (<c>'v'</c>, <c>"v"</c>, <c>1</c> as written), else null.</summary>
    private static string? ConstantValue(SmaLang.StatementAst statement)
    {
        var expression = statement switch
        {
            SmaLang.CommandExpressionAst ce => ce.Expression,
            SmaLang.PipelineAst { PipelineElements: [SmaLang.CommandExpressionAst ce] } => ce.Expression,
            _ => null,
        };
        return expression switch
        {
            SmaLang.StringConstantExpressionAst s => s.Value,
            SmaLang.ConstantExpressionAst { Value: { } v } => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    /// <summary>
    /// One argument of a wrapper body as the bash word that passes the same value; null when the
    /// value is computed at run time.
    ///
    /// <para>
    /// A bareword written plainly (<c>--flag</c>, <c>~/notes.md</c>, <c>*.md</c>) stays bare, so the
    /// host's word expansion treats its <c>~</c> and globs as it always did. Anything else — a quoted
    /// string, a bareword with a backtick escape or embedded quotes — is quoted from its VALUE.
    /// </para>
    /// </summary>
    private static string? BashWordFor(SmaLang.CommandElementAst element)
    {
        switch (element)
        {
            case SmaLang.StringConstantExpressionAst
            {
                StringConstantType: SmaLang.StringConstantType.BareWord
            } bare when bare.Extent.Text == bare.Value && bare.Value.All(c => BashAliasExpansion.IsInert(c) || c is '~' or '*' or '?' or '[' or ']'):
                return bare.Value;
            case SmaLang.StringConstantExpressionAst constant:
                return BashAliasExpansion.Quote(constant.Value);
            // `-flag` is passed to a native program as written; `-flag:value` as `-flag:value`.
            case SmaLang.CommandParameterAst { Argument: null } parameter:
                return BashAliasExpansion.Quote(parameter.Extent.Text);
            case SmaLang.CommandParameterAst { Argument: SmaLang.StringConstantExpressionAst argument } parameter:
                return BashAliasExpansion.Quote($"-{parameter.ParameterName}:{argument.Value}");
            default:
                return null;
        }
    }

    /// <summary>
    /// First invoked command name in a thin wrapper function body, or null when the body is
    /// genuine PowerShell that must not be re-routed to a PTY.
    /// </summary>
    private static string? FirstCommandToken(string? body) => ParseWrapperBody(body).Head;

    /// <summary>
    /// A <c>NAME=value</c> assignment word: NAME a shell identifier, the value anything (empty
    /// included, and quoted — <c>X='a b'</c> — which the value is then read from). The same
    /// grammar as the frontend's <c>ASSIGNMENT</c> in <c>process-resume.ts</c>, which finds the
    /// program behind such a prefix in a recorded argv.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex EnvAssignment =
        new(@"^[A-Za-z_][A-Za-z0-9_]*=", System.Text.RegularExpressions.RegexOptions.Compiled);
}
