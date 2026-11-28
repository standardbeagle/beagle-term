# Code intelligence from the host's provider (lci first). The service is the daemon's
# CodeIntelPowerShellService, which answers through the same handler as the code.* RPCs, so
# root containment and bounds are the RPC's own. Every object carries Root and RepoPath (the
# project root it describes) and root-relative Path values, like the git functions.

# The project a function asks about: the git worktree root of $Dir when there is one (lci indexes
# per root, and a subdirectory would be a second index), else $Dir itself.
function Resolve-BeagleCodeRoot {
    param([string]$Dir, [System.Threading.CancellationToken]$Token)
    $git = $global:__BeagleGitService
    if ($null -ne $git) {
        try {
            $root = $git.GetRepositoryRoot($Dir, $Token).GetAwaiter().GetResult()
            if (-not [string]::IsNullOrWhiteSpace($root)) { return [System.IO.Path]::GetFullPath($root) }
        } catch { }
    }
    return $Dir
}

# An answer the provider could not give is not an error: say why, and return nothing.
function Test-BeagleCodeAnswer {
    param($Answer)
    if ($Answer.Available) { return $true }
    $msg = "Code intelligence unavailable ($($Answer.Reason))"
    if ($Answer.Hint) { $msg += ": $($Answer.Hint)" }
    Write-Warning $msg
    return $false
}

function Find-Code {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Query,

        [Parameter()]
        [ValidateSet('literal','regex','semantic')]
        [string]$Mode = 'literal',

        [Parameter()]
        [string[]]$Path,

        [Parameter()]
        [ValidateRange(1, 1000)]
        [int]$Max = 100,

        [Parameter()]
        [switch]$IgnoreCase,

        [Parameter()]
        [string]$Root
    )

    $svc = $global:__BeagleCodeIntelService
    $ct = [System.Threading.CancellationToken]::None
    if (-not $Root) { $Root = Resolve-BeagleCodeRoot -Dir $PWD.ProviderPath -Token $ct }
    $pathArg = $null
    if ($Path) {
        # Relative paths are the caller's: resolve them against $PWD, the service holds them to the root.
        $pathArg = [string[]]@($Path | ForEach-Object {
            if ([System.IO.Path]::IsPathFullyQualified($_)) { $_ } else { [System.IO.Path]::GetFullPath((Join-Path $PWD.ProviderPath $_)) }
        })
    }

    $answer = $svc.SearchAsync($Root, $Query, $Mode, $pathArg, $Max, [bool]$IgnoreCase, $ct).GetAwaiter().GetResult()
    if (-not (Test-BeagleCodeAnswer $answer)) { return }

    foreach ($hit in $answer.Hits) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleCodeSearchHit'
            Path = $hit.Path
            Line = $hit.Line
            Column = $hit.Column
            Match = $hit.Match
            Block = if ($hit.Context) { $hit.Context.BlockName } else { $null }
            BlockType = if ($hit.Context) { $hit.Context.BlockType } else { $null }
            Text = if ($hit.Context -and $hit.Context.Lines.Count -gt 0) { $hit.Context.Lines -join "`n" } else { $null }
            Score = $hit.Score
            Provider = $answer.Provider
            Root = $answer.Root
            RepoPath = $answer.Root
        }
    }
    if ($answer.Truncated) { Write-Verbose "More than $Max matches; raise -Max to see more." }
}

function Get-CodeSummary {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Path,

        [Parameter()]
        [ValidateRange(1, 16)]
        [int]$Depth,

        [Parameter()]
        [string]$Root
    )

    $svc = $global:__BeagleCodeIntelService
    $ct = [System.Threading.CancellationToken]::None
    if (-not $Root) { $Root = Resolve-BeagleCodeRoot -Dir $PWD.ProviderPath -Token $ct }
    $pathArg = $null
    if ($Path) {
        $pathArg = if ([System.IO.Path]::IsPathFullyQualified($Path)) { $Path } else { [System.IO.Path]::GetFullPath((Join-Path $PWD.ProviderPath $Path)) }
    }

    $depthArg = $null
    if ($PSBoundParameters.ContainsKey('Depth')) { $depthArg = [Nullable[int]]$Depth }
    $answer = $svc.SummaryAsync($Root, $pathArg, $depthArg, $ct).GetAwaiter().GetResult()
    if (-not (Test-BeagleCodeAnswer $answer)) { return }

    [PSCustomObject]@{
        PSTypeName = 'BeagleCodeSummary'
        Path = $answer.Path
        Files = $answer.Files
        Symbols = $answer.Symbols
        Loc = $answer.Loc
        ModuleCount = $answer.ModuleCount
        Languages = @($answer.Languages | ForEach-Object { [PSCustomObject]@{ Name = $_.Name; Files = $_.Files; Loc = $_.Loc } })
        EntryPoints = @($answer.EntryPoints | ForEach-Object { [PSCustomObject]@{ Name = $_.Name; Path = $_.Path; Line = $_.Line } })
        Modules = @($answer.Modules | ForEach-Object { [PSCustomObject]@{ Path = $_.Path; Files = $_.Files; Symbols = $_.Symbols; Loc = $_.Loc; Summary = $_.Summary } })
        Text = $answer.Text
        Provider = $answer.Provider
        Root = $answer.Root
        RepoPath = $answer.Root
    }
}
