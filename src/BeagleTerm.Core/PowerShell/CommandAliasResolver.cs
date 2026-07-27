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

            // Shell -c "..." is a one-shot command, not a TUI — route to PS SDK
            if (IsNonInteractiveShellInvocation(trimmed, token)) continue;

            // Unknown command — need Get-Command to determine
            return null;
        }

        // All segments were recognized as PS-native
        return false;
    }

    /// <summary>
    /// Determines whether a command should run in PTY mode or PS SDK.
    /// Uses Get-Command in the runspace as the source of truth.
    /// </summary>
    public static bool ShouldUsePty(string command, System.Management.Automation.Runspaces.Runspace runspace)
    {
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
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddCommand("Get-Command")
              .AddParameter("Name", token)
              .AddParameter("ErrorAction", "SilentlyContinue");

            var result = ps.Invoke();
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

            // Application or ExternalScript → PTY (unless it's a shell -c one-shot)
            if (cmdInfo.CommandType == System.Management.Automation.CommandTypes.Application ||
                cmdInfo.CommandType == System.Management.Automation.CommandTypes.ExternalScript)
            {
                if (IsNonInteractiveShellInvocation(trimmed, token))
                    continue; // one-shot shell command — stay in PS SDK
                return true;
            }

            // Cmdlet, Function, Alias, Script, Filter, Configuration → PS SDK
        }

        return false;
    }
}
