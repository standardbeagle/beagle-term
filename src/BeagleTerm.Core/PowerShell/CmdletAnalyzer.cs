using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Analyzes PowerShell commands to detect potential interactive prompts
/// </summary>
public sealed class CmdletAnalyzer
{
    private readonly Runspace _runspace;

    // Known interactive cmdlets that always prompt
    private static readonly HashSet<string> KnownInteractiveCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Read-Host",
        "Get-Credential",
        "Out-GridView",
        "Show-Command"
    };

    // Known TUI/full-screen applications that always need PTY mode.
    // Native executables (git, docker, ssh, wsl, etc.) route to PTY automatically
    // via CommandType.Application detection — they don't need to be listed here.
    private static readonly HashSet<string> KnownTuiCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        // Editors
        "vim", "nvim", "vi", "nano", "emacs", "helix", "hx", "micro", "kakoune", "kak",
        // System monitors
        "htop", "btop", "top", "atop", "glances", "bpytop", "gotop", "ytop", "zenith",
        // Pagers
        "less", "more",
        // Git TUIs
        "lazygit", "tig", "gitui",
        // Container/k8s TUIs
        "lazydocker", "k9s", "dive",
        // Terminal multiplexers
        "tmux", "screen", "zellij",
        // File managers
        "mc", "ranger", "nnn", "lf", "yazi", "broot", "xplr",
        // Fuzzy finders
        "fzf", "sk",
        // AI CLIs
        "claude", "aider", "opencode",
        // Disk usage TUIs
        "ncdu", "duf", "dust",
        // Network TUIs
        "bandwhich", "trippy",
        // Database TUIs
        "pgcli", "mycli", "litecli", "usql"
    };

    // Cmdlets that might prompt based on parameters
    private static readonly HashSet<string> ConditionallyInteractiveCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remove-Item",
        "Stop-Process",
        "Clear-Content",
        "Set-ExecutionPolicy",
        "Uninstall-Module",
        "Update-Module",
        "Install-Module",
        "Invoke-Command"
    };

    public CmdletAnalyzer(Runspace runspace)
    {
        _runspace = runspace;
    }

    /// <summary>
    /// Analyzes a command to determine if it might require interactive input
    /// </summary>
    public CommandAnalysis AnalyzeCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new CommandAnalysis { RequiresInteraction = false };

        var trimmed = command.Trim();

        // Extract first command/token
        var firstToken = ExtractFirstToken(trimmed);

        // Check if it's a known TUI application
        if (KnownTuiCommands.Contains(firstToken))
        {
            return new CommandAnalysis
            {
                RequiresInteraction = true,
                Reason = InteractionReason.KnownTuiApplication,
                RecommendPty = true,
                CommandName = firstToken
            };
        }

        // Check if it's a known interactive cmdlet
        if (KnownInteractiveCmdlets.Contains(firstToken))
        {
            return new CommandAnalysis
            {
                RequiresInteraction = true,
                Reason = InteractionReason.KnownInteractiveCmdlet,
                RecommendPty = false, // Can handle with rich prompts
                CommandName = firstToken
            };
        }

        // Check for conditionally interactive cmdlets
        if (ConditionallyInteractiveCmdlets.Contains(firstToken))
        {
            var hasConfirmBypass = HasConfirmBypass(trimmed);
            if (!hasConfirmBypass)
            {
                return new CommandAnalysis
                {
                    RequiresInteraction = true,
                    Reason = InteractionReason.MayPromptForConfirmation,
                    RecommendPty = false,
                    CommandName = firstToken,
                    CanBypassWithConfirm = true
                };
            }
        }

        // Analyze for mandatory parameters that might prompt
        var mandatoryAnalysis = AnalyzeMandatoryParameters(firstToken, trimmed);
        if (mandatoryAnalysis.HasMissingMandatory)
        {
            return new CommandAnalysis
            {
                RequiresInteraction = true,
                Reason = InteractionReason.MissingMandatoryParameter,
                RecommendPty = false,
                CommandName = firstToken,
                MissingParameters = mandatoryAnalysis.MissingParameters
            };
        }

        // Check for pipeline that might include interactive elements
        if (command.Contains('|'))
        {
            var pipelineAnalysis = AnalyzePipeline(command);
            if (pipelineAnalysis.RequiresInteraction)
            {
                return pipelineAnalysis;
            }
        }

        return new CommandAnalysis
        {
            RequiresInteraction = false,
            CommandName = firstToken
        };
    }

    /// <summary>
    /// Checks if the command should run in PTY mode by default
    /// </summary>
    public bool ShouldUsePty(string command)
    {
        var analysis = AnalyzeCommand(command);
        return analysis.RecommendPty;
    }

    private static string ExtractFirstToken(string command)
    {
        // Handle common prefixes
        var trimmed = command.TrimStart();

        // Skip & invocation operator
        if (trimmed.StartsWith('&'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        // Skip . dot-source operator
        if (trimmed.StartsWith('.') && trimmed.Length > 1 && trimmed[1] == ' ')
        {
            trimmed = trimmed[2..].TrimStart();
        }

        // Find end of first token
        var match = Regex.Match(trimmed, @"^([^\s|;&]+)");
        return match.Success ? match.Groups[1].Value : trimmed;
    }

    private static bool HasConfirmBypass(string command)
    {
        // Check for -Confirm:$false or -Force
        return Regex.IsMatch(command, @"-Confirm:\s*\$false", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(command, @"-Force\b", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(command, @"\$ConfirmPreference\s*=\s*['""]?None['""]?", RegexOptions.IgnoreCase);
    }

    private MandatoryParameterAnalysis AnalyzeMandatoryParameters(string cmdletName, string fullCommand)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;

            // Get command info
            ps.AddCommand("Get-Command")
              .AddParameter("Name", cmdletName)
              .AddParameter("ErrorAction", "SilentlyContinue");

            var result = ps.Invoke();
            if (result.Count == 0)
            {
                return new MandatoryParameterAnalysis { HasMissingMandatory = false };
            }

            var commandInfo = result[0].BaseObject as CommandInfo;
            if (commandInfo == null)
            {
                return new MandatoryParameterAnalysis { HasMissingMandatory = false };
            }

            // Get mandatory parameters
            var mandatoryParams = new List<string>();

            foreach (var paramSet in commandInfo.ParameterSets)
            {
                foreach (var param in paramSet.Parameters)
                {
                    if (param.IsMandatory && !IsCommonParameter(param.Name))
                    {
                        // Check if this parameter is provided in the command
                        var paramPattern = $@"-{param.Name}\b";
                        if (!Regex.IsMatch(fullCommand, paramPattern, RegexOptions.IgnoreCase))
                        {
                            // Check for positional binding
                            if (param.Position < 0 || !HasPositionalValue(fullCommand, param.Position))
                            {
                                mandatoryParams.Add(param.Name);
                            }
                        }
                    }
                }
            }

            return new MandatoryParameterAnalysis
            {
                HasMissingMandatory = mandatoryParams.Count > 0,
                MissingParameters = mandatoryParams
            };
        }
        catch
        {
            // If we can't analyze, assume no mandatory params missing
            return new MandatoryParameterAnalysis { HasMissingMandatory = false };
        }
    }

    private static bool IsCommonParameter(string name)
    {
        return name is "Verbose" or "Debug" or "ErrorAction" or "WarningAction" or
               "InformationAction" or "ErrorVariable" or "WarningVariable" or
               "InformationVariable" or "OutVariable" or "OutBuffer" or
               "PipelineVariable" or "WhatIf" or "Confirm";
    }

    private static bool HasPositionalValue(string command, int position)
    {
        // Simple heuristic: count non-parameter tokens
        var tokens = Regex.Split(command, @"\s+")
            .Where(t => !string.IsNullOrEmpty(t) && !t.StartsWith('-'))
            .ToList();

        // First token is the command itself
        return tokens.Count > position + 1;
    }

    private CommandAnalysis AnalyzePipeline(string command)
    {
        var segments = command.Split('|');

        foreach (var segment in segments)
        {
            var segmentAnalysis = AnalyzeCommand(segment.Trim());
            if (segmentAnalysis.RequiresInteraction)
            {
                return segmentAnalysis;
            }
        }

        return new CommandAnalysis { RequiresInteraction = false };
    }
}

/// <summary>
/// Result of command analysis
/// </summary>
public class CommandAnalysis
{
    /// <summary>
    /// Whether the command might require interactive input
    /// </summary>
    public bool RequiresInteraction { get; init; }

    /// <summary>
    /// Reason for potential interaction
    /// </summary>
    public InteractionReason Reason { get; init; }

    /// <summary>
    /// Whether to recommend running in PTY mode
    /// </summary>
    public bool RecommendPty { get; init; }

    /// <summary>
    /// The primary command/cmdlet name
    /// </summary>
    public string? CommandName { get; init; }

    /// <summary>
    /// List of missing mandatory parameters (if applicable)
    /// </summary>
    public List<string>? MissingParameters { get; init; }

    /// <summary>
    /// Whether adding -Confirm:$false or -Force would bypass the prompt
    /// </summary>
    public bool CanBypassWithConfirm { get; init; }
}

/// <summary>
/// Reason why a command might require interaction
/// </summary>
public enum InteractionReason
{
    None,
    KnownTuiApplication,
    KnownInteractiveCmdlet,
    MayPromptForConfirmation,
    MissingMandatoryParameter,
    PipelineContainsInteractive
}

/// <summary>
/// Result of mandatory parameter analysis
/// </summary>
internal class MandatoryParameterAnalysis
{
    public bool HasMissingMandatory { get; init; }
    public List<string> MissingParameters { get; init; } = new();
}
