# Smart cd (docs/features/smart-cd.md): `cd <words>` that are not a directory jump to the best frecency match, as
# zoxide's `z` does; `z` is the same command by its zoxide name, `zi` / `cd -i` choose from a list. The service is the
# daemon's SmartCdPowerShellService: these functions only pass it the words and the current directory, and every
# decision (zoxide or the built-in record, which match wins, whether to ask) is the daemon's.
#
# A single word that names a directory from here always goes to the plain cd: an existing path is never redirected, and
# when nothing matches the plain cd's own error is what the user sees.
#
# `cd` is an alias of Invoke-BeagleCdAlias, whose plain cd is whatever `cd` was before (ps-bash's Invoke-BashCd, else
# Set-Location) — what a lone cd ran before, in both modes (ps-bash does not transpile a lone cd). A ~/.psbashrc or
# profile that defines its own cd, z or zi replaces these.

function Invoke-BeagleSmartCd {
    param(
        [string[]]$Words = @(),
        [switch]$Interactive,
        [scriptblock]$Builtin,
        [scriptblock]$Jump
    )
    $__bcdService = $global:__BeagleSmartCd
    $__bcdSmart = ($null -ne $__bcdService) -and $__bcdService.Enabled

    # The plain cd, untouched: smart cd off, no words, or one word that names a directory from here. (Asked before, not
    # after: ps-bash's cd writes its error past any redirection, so a failed plain cd could not be taken back.)
    if (-not $Interactive -and
        (-not $__bcdSmart -or $Words.Count -eq 0 -or ($Words.Count -eq 1 -and (Test-BeagleCdTarget $Words[0])))) {
        $__bcdLast = Get-BeagleLastError
        & $Builtin
        Set-BeagleCdStatus $__bcdLast
        return
    }

    $__bcdCwd = (Get-Location -PSProvider FileSystem).ProviderPath
    $__bcdAnswer = $__bcdService.Resolve($Words, $__bcdCwd, [bool]$Interactive)
    $__bcdTarget = $null
    if ($__bcdAnswer.Verdict -eq 'go') {
        $__bcdTarget = $__bcdAnswer.Target
    } elseif ($__bcdAnswer.Verdict -eq 'pick') {
        $__bcdTarget = Select-BeagleSmartCdChoice -Answer $__bcdAnswer -Words $Words
        if ($null -eq $__bcdTarget) { return }
    }

    if ($null -eq $__bcdTarget) {
        if ($Interactive) {
            Write-Error -Message ("cd: no directory matches '" + ($Words -join ' ') + "'") -ErrorAction Continue
            $global:LASTEXITCODE = 1
            return
        }
        # Nothing matched: the plain cd, for its own error (and its failed status).
        $__bcdLast = Get-BeagleLastError
        & $Builtin
        Set-BeagleCdStatus $__bcdLast
        return
    }
    Enter-BeagleSmartCdTarget -Choice $__bcdTarget -Jump $Jump
}

# A failed plain cd reports exit 1, as bash's cd does. Neither plain cd says so itself: ps-bash's module-mode cd
# (Invoke-BashCd) sets $LASTEXITCODE to 0 and lets Set-Location's error pass through an inner script, so the cmdlet
# succeeds; Set-Location sets nothing. A bash-mode `cd /missing` therefore showed a green tick (BashExitStatus reads
# $LASTEXITCODE in bash mode). A failure is an error record the cd added: the newest entry of $Error changed (not its
# count, which stops at $MaximumErrorCount). A cd that succeeds is left alone.
function Get-BeagleLastError {
    if ($global:Error.Count -gt 0) { return , $global:Error[0] }
    return $null
}

function Set-BeagleCdStatus {
    param($Before)
    if ($global:Error.Count -gt 0 -and -not [object]::ReferenceEquals($global:Error[0], $Before)) {
        $global:LASTEXITCODE = 1
    }
}

# Whether the plain cd would find this word as a directory (relative to here, ~, an absolute path). A word the provider
# cannot even read is the plain cd's to report.
function Test-BeagleCdTarget {
    param([string]$Word)
    try { return [bool](Test-Path -Path $Word -PathType Container -ErrorAction Stop) }
    catch { return $true }
}

# Goes to a chosen directory with the mode's own cd, then says where it went. A directory on ANOTHER host cannot be
# entered from this runspace: the jump is handed to the window as a BeagleTerm.SmartCdJump row, and the window
# retargets its console to that host (connecting it if needed) and runs the cd there.
function Enter-BeagleSmartCdTarget {
    param($Choice, [scriptblock]$Jump)
    if ($Choice.Host) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleTerm.SmartCdJump'
            Host       = $Choice.Host
            HostKind   = $Choice.HostKind
            HostUri    = $Choice.HostUri
            HostLabel  = $Choice.HostLabel
            Path       = $Choice.Path
            Label      = $Choice.Label
        }
        return
    }
    $__bcdBefore = (Get-Location).Path
    $env:__BEAGLE_CD_DEST = $Choice.Path
    $__bcdLast = Get-BeagleLastError
    try { & $Jump }
    finally { Remove-Item Env:__BEAGLE_CD_DEST -ErrorAction SilentlyContinue }
    Set-BeagleCdStatus $__bcdLast
    if ((Get-Location).Path -ne $__bcdBefore) { Write-Output ([char]0x2192 + ' ' + $Choice.Label) }
}

# The picker: the console's own choice card (PromptForChoice), one numbered row per directory.
function Select-BeagleSmartCdChoice {
    param($Answer, [string[]]$Words)
    $__bcdChoices = [System.Collections.ObjectModel.Collection[System.Management.Automation.Host.ChoiceDescription]]::new()
    $__bcdIndex = 0
    foreach ($__bcdCandidate in $Answer.Candidates) {
        $__bcdIndex++
        $__bcdChoices.Add([System.Management.Automation.Host.ChoiceDescription]::new(
            ('&' + $__bcdIndex + ' ' + $__bcdCandidate.Label), $__bcdCandidate.Detail))
    }
    if ($__bcdChoices.Count -eq 0) { return $null }
    $__bcdQuestion = if ($Words.Count -gt 0) { "Which directory did you mean by '" + ($Words -join ' ') + "'?" } else { 'Which directory?' }
    $__bcdPicked = $Host.UI.PromptForChoice('Smart cd', $__bcdQuestion, $__bcdChoices, 0)
    if ($__bcdPicked -lt 0 -or $__bcdPicked -ge $Answer.Candidates.Count) { return $null }
    return $Answer.Candidates[$__bcdPicked]
}

# The `cd` alias: Set-Location as ever, the smart lookup only when plain words matched no directory. A lone cd, z or zi
# in bash mode is not transpiled (ps-bash only takes a line it runs a builtin of its own for), so it lands here too.
function Invoke-BeagleCdAlias {
    if ($MyInvocation.ExpectingInput) { $input | & $global:__BeagleCdPlain @args; return }
    # Parameters (-Path, -LiteralPath, -PassThru), history (`cd -`, `cd +`) and non-strings are Set-Location's own,
    # splatted from $args itself so a parameter name stays a parameter name.
    $__bcdInteractive = $args.Count -ge 1 -and $args[0] -is [string] -and $args[0] -ceq '-i'
    $__bcdArgs = @($args | Select-Object -Skip ([int]$__bcdInteractive))
    $__bcdPlain = @($__bcdArgs | Where-Object { $_ -isnot [string] -or $_.StartsWith('-') -or $_ -eq '+' }).Count -eq 0
    if (-not $__bcdPlain) {
        if ($__bcdInteractive) { Write-Error -Message 'cd -i: give words to match, not options' -ErrorAction Continue; return }
        $__bcdLast = Get-BeagleLastError
        & $global:__BeagleCdPlain @args
        Set-BeagleCdStatus $__bcdLast
        return
    }
    Invoke-BeagleSmartCd -Words ([string[]]$__bcdArgs) -Interactive:$__bcdInteractive `
        -Builtin { & $global:__BeagleCdPlain @__bcdArgs } `
        -Jump { & $global:__BeagleCdPlain $env:__BEAGLE_CD_DEST }
}

function z { Invoke-BeagleCdAlias @args }
function zi { Invoke-BeagleCdAlias -i @args }

# Called by the host once ps-bash is loaded (PowerShellHost.InstallSmartCd), whose own `cd` (Invoke-BashCd: Set-Location
# plus the process directory) is then the plain cd this one runs first. Before ps-bash, or without it, Set-Location.
function Install-BeagleSmartCd {
    $__bcdCurrent = Get-Command cd -ErrorAction SilentlyContinue
    $global:__BeagleCdPlain = if ($__bcdCurrent -is [System.Management.Automation.AliasInfo] -and
        $null -ne $__bcdCurrent.ResolvedCommand -and $__bcdCurrent.ResolvedCommand.Name -ne 'Invoke-BeagleCdAlias') {
        $__bcdCurrent.ResolvedCommand
    } else {
        Get-Command Set-Location
    }
    Set-Alias -Name cd -Value Invoke-BeagleCdAlias -Scope Global -Option AllScope -Force
}
