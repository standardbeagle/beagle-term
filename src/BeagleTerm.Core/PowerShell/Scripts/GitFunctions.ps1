# The RepoPath a widget-bearing object carries. Always the worktree ROOT (`git rev-parse
# --show-toplevel`), never $PWD: the file paths in these objects are root-relative porcelain
# paths, and the panel hands them back to git.stage / git.unstage with RepoPath as the cwd.
# A panel spawned from a subdirectory could not stage anything while RepoPath was $PWD.
# Falls back to the directory itself outside a worktree so the object still renders.
function Resolve-BeagleGitRepoPath {
    param($Service, [string]$Dir, [System.Threading.CancellationToken]$Token)
    $root = $Service.GetRepositoryRoot($Dir, $Token).GetAwaiter().GetResult()
    if ([string]::IsNullOrWhiteSpace($root)) { return $Dir }
    return [System.IO.Path]::GetFullPath($root)
}

function Get-GitLog {
    [CmdletBinding()]
    param(
        [Parameter()]
        [int]$Count = 25,

        [Parameter()]
        [string]$Path,

        [Parameter()]
        [string]$Author,

        [Parameter()]
        [string]$Since,

        [Parameter()]
        [string]$Until,

        [Parameter()]
        [string]$Branch
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $pathArg = if ($PSBoundParameters.ContainsKey('Path')) { $Path } else { $null }
    $authorArg = if ($PSBoundParameters.ContainsKey('Author')) { $Author } else { $null }
    $sinceArg = if ($PSBoundParameters.ContainsKey('Since')) { $Since } else { $null }
    $untilArg = if ($PSBoundParameters.ContainsKey('Until')) { $Until } else { $null }
    $branchArg = if ($PSBoundParameters.ContainsKey('Branch')) { $Branch } else { $null }

    $commits = $svc.GetLog($dir, $Count, $pathArg, $authorArg, $sinceArg, $untilArg, $branchArg, $ct).GetAwaiter().GetResult()

    foreach ($c in $commits) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitCommit'
            Hash = $c.Hash
            ShortHash = $c.ShortHash
            Author = $c.Author
            AuthorEmail = $c.AuthorEmail
            AuthorDate = $c.AuthorDate
            Subject = $c.Subject
            Body = $c.Body
            Parents = $c.Parents
            Refs = $c.Refs
            Tags = $c.Tags
            Branches = $c.Branches
        }
    }
}

function Get-GitStatus {
    [CmdletBinding()]
    param(
        # Where to look, when it is not the current folder (`git -C`).
        [Parameter()]
        [string]$Directory
    )

    $svc = $global:__BeagleGitService
    $dir = if ($Directory) { $Directory } else { $PWD.Path }
    $ct = [System.Threading.CancellationToken]::None

    $status = $svc.GetStatus($dir, $ct).GetAwaiter().GetResult()

    $stagedList = @()
    foreach ($f in $status.Staged) {
        $stagedList += [PSCustomObject]@{ Path = $f.Path; State = $f.State.ToString(); OldPath = $f.OldPath }
    }

    $unstagedList = @()
    foreach ($f in $status.Unstaged) {
        $unstagedList += [PSCustomObject]@{ Path = $f.Path; State = $f.State.ToString(); OldPath = $f.OldPath }
    }

    $untrackedList = @()
    foreach ($f in $status.Untracked) {
        $untrackedList += [PSCustomObject]@{ Path = $f.Path; State = $f.State.ToString() }
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitStatus'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        Branch = $status.Branch
        TrackingBranch = $status.TrackingBranch
        Ahead = $status.Ahead
        Behind = $status.Behind
        Staged = $stagedList
        Unstaged = $unstagedList
        Untracked = $untrackedList
        HasConflicts = $status.HasConflicts
        StagedCount = $status.Staged.Count
        UnstagedCount = $status.Unstaged.Count
        UntrackedCount = $status.Untracked.Count
    }
}

function Get-GitBranch {
    [CmdletBinding()]
    param(
        [Parameter()]
        [switch]$All
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $branches = $svc.GetBranches($dir, $All.IsPresent, $ct).GetAwaiter().GetResult()

    foreach ($b in $branches) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitBranch'
            Name = $b.Name
            IsCurrent = $b.IsCurrent
            IsRemote = $b.IsRemote
            TrackingBranch = $b.TrackingBranch
            LastCommitHash = $b.LastCommitHash
            LastCommitSubject = $b.LastCommitSubject
            LastCommitDate = $b.LastCommitDate
            Ahead = $b.AheadCount
            Behind = $b.BehindCount
        }
    }
}

function New-GitBranch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [string]$StartPoint
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $startArg = if ($PSBoundParameters.ContainsKey('StartPoint')) { $StartPoint } else { $null }
    $result = $svc.CreateBranch($dir, $Name, $startArg, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    # Return info about the newly created branch
    $branches = $svc.GetBranches($dir, $false, $ct).GetAwaiter().GetResult()
    $newBranch = $branches | Where-Object { $_.Name -eq $Name } | Select-Object -First 1
    if ($newBranch) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitBranch'
            Name = $newBranch.Name
            IsCurrent = $newBranch.IsCurrent
            IsRemote = $newBranch.IsRemote
            TrackingBranch = $newBranch.TrackingBranch
            LastCommitHash = $newBranch.LastCommitHash
            LastCommitSubject = $newBranch.LastCommitSubject
            LastCommitDate = $newBranch.LastCommitDate
            Ahead = $newBranch.AheadCount
            Behind = $newBranch.BehindCount
        }
    }
}

function Remove-GitBranch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [switch]$Force
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.DeleteBranch($dir, $Name, $Force.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Switch-GitBranch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.SwitchBranch($dir, $Name, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Get-GitRemote {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $remotes = $svc.GetRemotes($dir, $ct).GetAwaiter().GetResult()

    foreach ($r in $remotes) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitRemote'
            Name = $r.Name
            FetchUrl = $r.FetchUrl
            PushUrl = $r.PushUrl
        }
    }
}

function Add-GitFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true)]
        [string[]]$Path
    )

    begin {
        $allPaths = [System.Collections.Generic.List[string]]::new()
    }

    process {
        foreach ($p in $Path) {
            $allPaths.Add($p)
        }
    }

    end {
        $svc = $global:__BeagleGitService
        $dir = $PWD.Path
        $ct = [System.Threading.CancellationToken]::None

        $result = $svc.StageFiles($dir, $allPaths, $ct).GetAwaiter().GetResult()

        if ($result.ExitCode -ne 0) {
            Write-Error $result.Stderr
        }
    }
}

function Remove-GitStaged {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true)]
        [string[]]$Path
    )

    begin {
        $allPaths = [System.Collections.Generic.List[string]]::new()
    }

    process {
        foreach ($p in $Path) {
            $allPaths.Add($p)
        }
    }

    end {
        $svc = $global:__BeagleGitService
        $dir = $PWD.Path
        $ct = [System.Threading.CancellationToken]::None

        $result = $svc.UnstageFiles($dir, $allPaths, $ct).GetAwaiter().GetResult()

        if ($result.ExitCode -ne 0) {
            Write-Error $result.Stderr
        }
    }
}

function New-GitCommit {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Message,

        [Parameter()]
        [switch]$Amend
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.Commit($dir, $Message, $Amend.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    # Return the newly created commit
    $commits = $svc.GetLog($dir, 1, $null, $null, $null, $null, $null, $ct).GetAwaiter().GetResult()
    if ($commits.Count -gt 0) {
        $c = $commits[0]
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitCommit'
            Hash = $c.Hash
            ShortHash = $c.ShortHash
            Author = $c.Author
            AuthorEmail = $c.AuthorEmail
            AuthorDate = $c.AuthorDate
            Subject = $c.Subject
            Body = $c.Body
            Parents = $c.Parents
            Refs = $c.Refs
            Tags = $c.Tags
            Branches = $c.Branches
        }
    }
}

function Push-Git {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Remote,

        [Parameter()]
        [string]$Branch,

        [Parameter()]
        [switch]$SetUpstream
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $remoteArg = if ($PSBoundParameters.ContainsKey('Remote')) { $Remote } else { $null }
    $branchArg = if ($PSBoundParameters.ContainsKey('Branch')) { $Branch } else { $null }

    $result = $svc.Push($dir, $remoteArg, $branchArg, $SetUpstream.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Pull-Git {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Remote,

        [Parameter()]
        [string]$Branch,

        [Parameter()]
        [switch]$Rebase
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $remoteArg = if ($PSBoundParameters.ContainsKey('Remote')) { $Remote } else { $null }
    $branchArg = if ($PSBoundParameters.ContainsKey('Branch')) { $Branch } else { $null }

    $result = $svc.Pull($dir, $remoteArg, $branchArg, $Rebase.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Fetch-Git {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Remote,

        [Parameter()]
        [switch]$Prune
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $remoteArg = if ($PSBoundParameters.ContainsKey('Remote')) { $Remote } else { $null }

    $result = $svc.Fetch($dir, $remoteArg, $Prune.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Get-GitDiff {
    [CmdletBinding()]
    param(
        [Parameter()]
        [switch]$Staged,

        [Parameter()]
        [string]$Path,

        [Parameter()]
        [string]$From,

        [Parameter()]
        [string]$To
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    if ($PSBoundParameters.ContainsKey('From') -and $PSBoundParameters.ContainsKey('To')) {
        $diff = $svc.GetDiffBetween($dir, $From, $To, $ct).GetAwaiter().GetResult()
    } else {
        $pathArg = if ($PSBoundParameters.ContainsKey('Path')) { $Path } else { $null }
        $diff = $svc.GetDiff($dir, $Staged.IsPresent, $pathArg, $ct).GetAwaiter().GetResult()
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitDiff'
        FilesChanged = $diff.Stats.FilesChanged
        Insertions = $diff.Stats.Insertions
        Deletions = $diff.Stats.Deletions
        Files = @(foreach ($f in $diff.Files) {
            [PSCustomObject]@{
                Path = $f.Path
                OldPath = $f.OldPath
                Insertions = $f.Insertions
                Deletions = $f.Deletions
                IsBinary = $f.IsBinary
                Hunks = @(foreach ($h in $f.Hunks) {
                    [PSCustomObject]@{
                        Header = $h.Header
                        OldStart = $h.OldStart
                        OldCount = $h.OldCount
                        NewStart = $h.NewStart
                        NewCount = $h.NewCount
                        Lines = @(foreach ($l in $h.Lines) {
                            [PSCustomObject]@{
                                Type = $l.Type.ToString()
                                Content = $l.Content
                                OldLineNumber = $l.OldLineNumber
                                NewLineNumber = $l.NewLineNumber
                            }
                        })
                    }
                })
            }
        })
    }
}

function Show-GitDag {
    [CmdletBinding()]
    param(
        [Parameter()]
        [int]$Count = 50,

        [Parameter()]
        [switch]$All,

        # Where to look, when it is not the current folder (`git -C`).
        [Parameter()]
        [string]$Directory
    )

    $svc = $global:__BeagleGitService
    $dir = if ($Directory) { $Directory } else { $PWD.Path }
    $ct = [System.Threading.CancellationToken]::None

    $dag = $svc.GetDag($dir, $Count, $All.IsPresent, $ct).GetAwaiter().GetResult()

    $obj = [PSCustomObject]@{
        PSTypeName = 'BeagleGitDag'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        Nodes = @(foreach ($n in $dag.Nodes) {
            [PSCustomObject]@{
                Hash = $n.Hash
                ShortHash = $n.ShortHash
                Subject = $n.Subject
                Author = $n.Author
                AuthorDate = $n.AuthorDate
                Parents = $n.Parents
                Refs = $n.Refs
                Column = $n.Column
            }
        })
        Edges = @(foreach ($e in $dag.Edges) {
            [PSCustomObject]@{
                From = $e.From
                To = $e.To
            }
        })
        MaxColumns = $dag.MaxColumns
        # The arguments, so a restored panel can ask git.dag for the same graph.
        Count = $Count
        All = $All.IsPresent
        __BeagleWidget = 'gitDag'
    }
    $obj
}

# Opens the rebase preview. The object names the repository and the base only: the panel asks the session server for the
# rest, which also has the user's draft.
function Show-GitHistory {
    [CmdletBinding()]
    param(
        # Where to put the commits, as `git rebase` takes it.
        [Parameter(Mandatory, Position = 0)]
        [string]$Onto,

        # Where to look, when it is not the current folder (`git -C`).
        [Parameter()]
        [string]$Directory
    )

    $svc = $global:__BeagleGitService
    $dir = if ($Directory) { $Directory } else { $PWD.Path }
    $ct = [System.Threading.CancellationToken]::None
    $base = $svc.GetLastingName($dir, $Onto, $ct).GetAwaiter().GetResult()
    if (-not $base) {
        Write-Error "There is no branch, tag or commit called $Onto."
        return
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitHistory'
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        requestedOnto = $base
        __BeagleWidget = 'gitHistory'
    }
}

function Get-GitBlame {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Path,

        [Parameter()]
        [int]$StartLine,

        [Parameter()]
        [int]$EndLine,

        # Where to look, when it is not the current folder (`git -C`).
        [Parameter()]
        [string]$Directory
    )

    $svc = $global:__BeagleGitService
    $dir = if ($Directory) { $Directory } else { $PWD.Path }
    $ct = [System.Threading.CancellationToken]::None

    $startArg = if ($PSBoundParameters.ContainsKey('StartLine')) { [System.Nullable[int]]$StartLine } else { [System.Nullable[int]]$null }
    $endArg = if ($PSBoundParameters.ContainsKey('EndLine')) { [System.Nullable[int]]$EndLine } else { [System.Nullable[int]]$null }

    $blame = $svc.GetBlame($dir, $Path, $startArg, $endArg, $ct).GetAwaiter().GetResult()

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitBlame'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        Path = $blame.Path
        Lines = @(foreach ($l in $blame.Lines) {
            [PSCustomObject]@{
                Hash = $l.Hash
                ShortHash = $l.ShortHash
                Author = $l.Author
                AuthorEmail = $l.AuthorEmail
                AuthorDate = $l.AuthorDate
                LineNumber = $l.LineNumber
                Content = $l.Content
                OriginalPath = $l.OriginalPath
                OriginalLineNumber = $l.OriginalLineNumber
                IsRepeated = $l.IsRepeated
            }
        })
        Authors = $blame.Authors
        # The requested range (null = the whole file), so a restored panel re-asks git.blame for it.
        StartLine = $startArg
        EndLine = $endArg
    }
}

function Get-GitStash {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $entries = $svc.ListStash($dir, $ct).GetAwaiter().GetResult()

    foreach ($e in $entries) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitStash'
            Index = $e.Index
            Message = $e.Message
            Branch = $e.Branch
            Date = $e.Date
            Hash = $e.Hash
        }
    }
}

function Push-GitStash {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Message,

        [Parameter()]
        [switch]$IncludeUntracked
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $msgArg = if ($PSBoundParameters.ContainsKey('Message')) { $Message } else { $null }
    $result = $svc.PushStash($dir, $msgArg, $IncludeUntracked.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    Write-Host 'Stash pushed successfully'
}

function Pop-GitStash {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [int]$Index = 0
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.PopStash($dir, [System.Nullable[int]]$Index, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    Write-Host "Stash@{$Index} popped successfully"
}

function Remove-GitStash {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [int]$Index
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.DropStash($dir, $Index, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    Write-Host "Stash@{$Index} dropped successfully"
}

function Apply-GitStash {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [int]$Index = 0
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.ApplyStash($dir, [System.Nullable[int]]$Index, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    Write-Host "Stash@{$Index} applied successfully"
}

function Get-GitReflog {
    [CmdletBinding()]
    param(
        [Parameter()]
        [int]$Count = 50
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $entries = $svc.GetReflog($dir, $Count, $ct).GetAwaiter().GetResult()

    foreach ($e in $entries) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitReflog'
            Hash = $e.ShortHash
            Action = $e.Action
            Message = $e.Message
            Date = $e.Date
        }
    }
}

function Get-GitTag {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $tags = $svc.ListTags($dir, $ct).GetAwaiter().GetResult()

    foreach ($t in $tags) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitTag'
            Name = $t.Name
            Hash = if ($t.Hash.Length -ge 8) { $t.Hash.Substring(0, 8) } else { $t.Hash }
            Tagger = $t.Tagger
            Date = $t.Date
            Message = $t.Message
            IsAnnotated = $t.IsAnnotated
        }
    }
}

function New-GitTag {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [string]$Message,

        [Parameter()]
        [string]$Hash
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $msgArg = if ($PSBoundParameters.ContainsKey('Message')) { $Message } else { $null }
    $hashArg = if ($PSBoundParameters.ContainsKey('Hash')) { $Hash } else { $null }

    $result = $svc.CreateTag($dir, $Name, $msgArg, $hashArg, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    # Return the newly created tag
    $tags = $svc.ListTags($dir, $ct).GetAwaiter().GetResult()
    $newTag = $tags | Where-Object { $_.Name -eq $Name } | Select-Object -First 1
    if ($newTag) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleGitTag'
            Name = $newTag.Name
            Hash = if ($newTag.Hash.Length -ge 8) { $newTag.Hash.Substring(0, 8) } else { $newTag.Hash }
            Tagger = $newTag.Tagger
            Date = $newTag.Date
            Message = $newTag.Message
            IsAnnotated = $newTag.IsAnnotated
        }
    }
}

function Remove-GitTag {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.DeleteTag($dir, $Name, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    Write-Host "Tag '$Name' deleted successfully"
}

function Start-GitBisect {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)]
        [string]$Bad,

        [Parameter(Mandatory=$true)]
        [string]$Good
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.StartBisect($dir, $Bad, $Good, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    $state = $svc.GetBisectState($dir, $ct).GetAwaiter().GetResult()
    $log = $svc.GetBisectLog($dir, $ct).GetAwaiter().GetResult()

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitBisect'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        IsActive = $state.IsActive
        Status = $state.Status
        Current = $state.Current
        Good = $state.Good
        Bad = $state.Bad
        StepsRemaining = $state.StepsRemaining
        FirstBad = $state.FirstBad
        Log = @(foreach ($e in $log) {
            [PSCustomObject]@{ Hash = $e.Hash; Action = $e.Action; Message = $e.Message }
        })
        __BeagleWidget = 'gitBisect'
    }
}

function Step-GitBisect {
    [CmdletBinding()]
    param(
        [Parameter(ParameterSetName='Good')]
        [switch]$Good,

        [Parameter(ParameterSetName='Bad')]
        [switch]$Bad,

        [Parameter(ParameterSetName='Skip')]
        [switch]$Skip
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    if ($Good) {
        $result = $svc.BisectGood($dir, $null, $ct).GetAwaiter().GetResult()
    } elseif ($Bad) {
        $result = $svc.BisectBad($dir, $null, $ct).GetAwaiter().GetResult()
    } elseif ($Skip) {
        $result = $svc.BisectSkip($dir, $null, $ct).GetAwaiter().GetResult()
    } else {
        Write-Error 'Specify -Good, -Bad, or -Skip'
        return
    }

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
        return
    }

    $state = $svc.GetBisectState($dir, $ct).GetAwaiter().GetResult()
    $log = $svc.GetBisectLog($dir, $ct).GetAwaiter().GetResult()

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitBisect'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        IsActive = $state.IsActive
        Status = $state.Status
        Current = $state.Current
        Good = $state.Good
        Bad = $state.Bad
        StepsRemaining = $state.StepsRemaining
        FirstBad = $state.FirstBad
        Log = @(foreach ($e in $log) {
            [PSCustomObject]@{ Hash = $e.Hash; Action = $e.Action; Message = $e.Message }
        })
        __BeagleWidget = 'gitBisect'
    }
}

function Stop-GitBisect {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.BisectReset($dir, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        Write-Error $result.Stderr
    }
}

function Get-GitBisectStatus {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $state = $svc.GetBisectState($dir, $ct).GetAwaiter().GetResult()
    $log = $svc.GetBisectLog($dir, $ct).GetAwaiter().GetResult()

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitBisect'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        IsActive = $state.IsActive
        Status = $state.Status
        Current = $state.Current
        Good = $state.Good
        Bad = $state.Bad
        StepsRemaining = $state.StepsRemaining
        FirstBad = $state.FirstBad
        Log = @(foreach ($e in $log) {
            [PSCustomObject]@{ Hash = $e.Hash; Action = $e.Action; Message = $e.Message }
        })
        __BeagleWidget = 'gitBisect'
    }
}

function Get-GitMergeState {
    [CmdletBinding()]
    param(
        # Where to look, when it is not the current folder (`git -C`).
        [Parameter()]
        [string]$Directory
    )

    $svc = $global:__BeagleGitService
    $dir = if ($Directory) { $Directory } else { $PWD.Path }
    $ct = [System.Threading.CancellationToken]::None

    $state = $svc.GetMergeState($dir, $ct).GetAwaiter().GetResult()
    $rebaseState = $svc.GetRebaseState($dir, $ct).GetAwaiter().GetResult()

    if (-not $state.IsMerging -and -not $state.IsRebasing -and -not $state.IsCherryPicking -and -not $state.IsReverting) {
        Write-Host 'No merge, rebase, cherry-pick, or revert in progress'
        return
    }

    $conflictFiles = @()
    foreach ($f in $state.ConflictedFiles) {
        $conflictFiles += [PSCustomObject]@{ Path = $f.Path; State = $f.State.ToString() }
    }

    $rebaseObj = $null
    if ($rebaseState) {
        $doneEntries = @()
        foreach ($e in $rebaseState.Done) {
            $doneEntries += [PSCustomObject]@{ Action = $e.Action; Hash = $e.Hash; Subject = $e.Subject }
        }
        $todoEntries = @()
        foreach ($e in $rebaseState.Todo) {
            $todoEntries += [PSCustomObject]@{ Action = $e.Action; Hash = $e.Hash; Subject = $e.Subject }
        }
        $rebaseObj = [PSCustomObject]@{
            IsInteractive = $rebaseState.IsInteractive
            CurrentStep = $rebaseState.CurrentStep
            TotalSteps = $rebaseState.TotalSteps
            CurrentCommit = $rebaseState.CurrentCommit
            OntoCommit = $rebaseState.OntoCommit
            HeadName = $rebaseState.HeadName
            CurrentSubject = $rebaseState.CurrentSubject
            OntoSubject = $rebaseState.OntoSubject
            OntoName = $rebaseState.OntoName
            Done = $doneEntries
            Todo = $todoEntries
        }
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleGitConflict'
        # The repository this object describes. A widget panel binds to (session, RepoPath) at
        # spawn time and stays on THAT repo: a later cd in the same session must not silently
        # re-point an open panel at a different working tree. It is the worktree ROOT, not $PWD:
        # the paths in this object are root-relative (porcelain v2), and stage/unstage run there.
        RepoPath = (Resolve-BeagleGitRepoPath $svc $dir $ct)
        IsMerging = $state.IsMerging
        IsRebasing = $state.IsRebasing
        IsCherryPicking = $state.IsCherryPicking
        IsReverting = $state.IsReverting
        MergeHead = $state.MergeHead
        RebaseHead = $state.RebaseHead
        OrigHead = $state.OrigHead
        Message = $state.Message
        ConflictedFiles = $conflictFiles
        ConflictCount = $conflictFiles.Count
        Rebase = $rebaseObj
        __BeagleWidget = 'gitConflict'
    }
}

function Merge-Git {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Branch,

        [Parameter()]
        [switch]$NoFf,

        [Parameter()]
        [switch]$Squash
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.Merge($dir, $Branch, $NoFf.IsPresent, $Squash.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        # Check if it's a conflict situation
        $mergeState = $svc.GetMergeState($dir, $ct).GetAwaiter().GetResult()
        if ($mergeState.ConflictedFiles.Count -gt 0) {
            Write-Warning "Merge has conflicts. Use Get-GitMergeState to view and resolve."
            Get-GitMergeState
            return
        }
        Write-Error $result.Stderr
        return
    }

    Write-Host $result.Stdout
}

function Abort-GitMerge {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.MergeAbort($dir, $ct).GetAwaiter().GetResult()
    if ($result.ExitCode -ne 0) { Write-Error $result.Stderr }
}

function Continue-GitMerge {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.MergeContinue($dir, $ct).GetAwaiter().GetResult()
    if ($result.ExitCode -ne 0) { Write-Error $result.Stderr }
}

function Start-GitRebase {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Onto,

        [Parameter()]
        [switch]$Interactive
    )

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.Rebase($dir, $Onto, $Interactive.IsPresent, $ct).GetAwaiter().GetResult()

    if ($result.ExitCode -ne 0) {
        $mergeState = $svc.GetMergeState($dir, $ct).GetAwaiter().GetResult()
        if ($mergeState.ConflictedFiles.Count -gt 0) {
            Write-Warning "Rebase has conflicts. Use Get-GitMergeState to view and resolve."
            Get-GitMergeState
            return
        }
        Write-Error $result.Stderr
        return
    }

    Write-Host $result.Stdout
}

function Continue-GitRebase {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.RebaseContinue($dir, $ct).GetAwaiter().GetResult()
    if ($result.ExitCode -ne 0) { Write-Error $result.Stderr; return }

    $rebaseState = $svc.GetRebaseState($dir, $ct).GetAwaiter().GetResult()
    if ($rebaseState) {
        Get-GitMergeState
    } else {
        Write-Host 'Rebase complete'
    }
}

function Abort-GitRebase {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.RebaseAbort($dir, $ct).GetAwaiter().GetResult()
    if ($result.ExitCode -ne 0) { Write-Error $result.Stderr }
}

function Skip-GitRebase {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleGitService
    $dir = $PWD.Path
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.RebaseSkip($dir, $ct).GetAwaiter().GetResult()
    if ($result.ExitCode -ne 0) { Write-Error $result.Stderr; return }

    $rebaseState = $svc.GetRebaseState($dir, $ct).GetAwaiter().GetResult()
    if ($rebaseState) {
        Get-GitMergeState
    } else {
        Write-Host 'Rebase complete'
    }
}

# Default display properties for git types
Update-TypeData -TypeName 'BeagleGitCommit' -DefaultDisplayPropertySet 'ShortHash', 'Subject', 'Author', 'AuthorDate' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitBranch' -DefaultDisplayPropertySet 'Name', 'IsCurrent', 'TrackingBranch', 'Ahead', 'Behind' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitRemote' -DefaultDisplayPropertySet 'Name', 'FetchUrl', 'PushUrl' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitStatus' -DefaultDisplayPropertySet 'Branch', 'Ahead', 'Behind', 'StagedCount', 'UnstagedCount', 'UntrackedCount' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitDiff' -DefaultDisplayPropertySet 'FilesChanged', 'Insertions', 'Deletions' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitDag' -DefaultDisplayPropertySet 'MaxColumns' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitBlame' -DefaultDisplayPropertySet 'Path' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitStash' -DefaultDisplayPropertySet 'Index', 'Message', 'Branch', 'Date' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitReflog' -DefaultDisplayPropertySet 'Hash', 'Action', 'Message', 'Date' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitTag' -DefaultDisplayPropertySet 'Name', 'Hash', 'Tagger', 'Date', 'IsAnnotated' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitBisect' -DefaultDisplayPropertySet 'Status', 'Current', 'StepsRemaining', 'IsActive' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleGitConflict' -DefaultDisplayPropertySet 'IsMerging', 'IsRebasing', 'ConflictCount' -Force -ErrorAction SilentlyContinue
