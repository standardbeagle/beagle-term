function Get-Process+ {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Name,

        [Parameter()]
        [Nullable[int]]$Id,

        [Parameter()]
        [string]$User,

        [Parameter()]
        [switch]$Tree,

        [Parameter()]
        [switch]$Threads,

        [Parameter()]
        [switch]$Connections,

        [Parameter()]
        [ValidateSet('Name','Cpu','Memory','Threads','Handles','StartTime','Id')]
        [string]$Sort = 'Name',

        [Parameter()]
        [switch]$Descending,

        [Parameter()]
        [Nullable[int]]$Top
    )

    $svc = $global:__BeagleProcessService
    $ct = [System.Threading.CancellationToken]::None

    $sortField = [BeagleTerm.PowerShell.Process.ProcessSortField]$Sort

    $nameVal = $null
    if ($PSBoundParameters.ContainsKey('Name')) { $nameVal = $Name }
    $idVal = $null
    if ($PSBoundParameters.ContainsKey('Id')) { $idVal = [Nullable[int]]$Id }
    $userVal = $null
    if ($PSBoundParameters.ContainsKey('User')) { $userVal = $User }
    $topVal = $null
    if ($PSBoundParameters.ContainsKey('Top')) { $topVal = [Nullable[int]]$Top }

    $results = $svc.GetProcessesAsync($nameVal, $idVal, $userVal, [bool]$Tree, [bool]$Threads, [bool]$Connections, $sortField, [bool]$Descending, $topVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleProcessEntry'
            Name = $entry.Name
            Id = $entry.Id
            CpuPercent = $entry.Resource.CpuPercent
            MemoryResident = $entry.Resource.MemoryResident
            MemoryVirtual = $entry.Resource.MemoryVirtual
            MemoryPercent = $entry.Resource.MemoryPercent
            ThreadCount = $entry.Resource.ThreadCount
            HandleCount = $entry.Resource.HandleCount
            User = $entry.User
            Status = $entry.Status.ToString()
            StartTime = $entry.StartTime
            Uptime = $entry.Uptime
            CommandLine = $entry.CommandLine
            ExecutablePath = $entry.ExecutablePath
            ParentId = $entry.ParentId
            Priority = $entry.Priority
            __BeagleWidget = 'processGrid'
        }
        $obj
    }
}

function Get-ProcessTree {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [Nullable[int]]$Root,

        [Parameter()]
        [Nullable[int]]$Depth
    )

    $svc = $global:__BeagleProcessService
    $ct = [System.Threading.CancellationToken]::None

    $rootVal = $null
    if ($PSBoundParameters.ContainsKey('Root')) { $rootVal = [Nullable[int]]$Root }
    $depthVal = $null
    if ($PSBoundParameters.ContainsKey('Depth')) { $depthVal = [Nullable[int]]$Depth }

    $results = $svc.GetProcessTreeAsync($rootVal, $depthVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleProcessEntry'
            Name = $entry.Name
            Id = $entry.Id
            CpuPercent = $entry.Resource.CpuPercent
            MemoryResident = $entry.Resource.MemoryResident
            MemoryVirtual = $entry.Resource.MemoryVirtual
            MemoryPercent = $entry.Resource.MemoryPercent
            ThreadCount = $entry.Resource.ThreadCount
            HandleCount = $entry.Resource.HandleCount
            User = $entry.User
            Status = $entry.Status.ToString()
            StartTime = $entry.StartTime
            Uptime = $entry.Uptime
            CommandLine = $entry.CommandLine
            ExecutablePath = $entry.ExecutablePath
            ParentId = $entry.ParentId
            Priority = $entry.Priority
            __BeagleWidget = 'processGrid'
        }
        $obj
    }
}

function Stop-Process+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [int]$Id,

        [Parameter()]
        [switch]$Graceful,

        [Parameter()]
        [int]$Timeout = 5,

        [Parameter()]
        [switch]$Tree
    )

    $svc = $global:__BeagleProcessService
    $ct = [System.Threading.CancellationToken]::None

    $success = $svc.StopProcessAsync($Id, [bool]$Graceful, $Timeout, [bool]$Tree, $ct).GetAwaiter().GetResult()

    if ($success) {
        [PSCustomObject]@{ Success = $true; Message = "Process $Id stopped successfully." }
    } else {
        [PSCustomObject]@{ Success = $false; Message = "Failed to stop process $Id." }
    }
}

Update-TypeData -TypeName 'BeagleProcessEntry' -DefaultDisplayPropertySet 'Name', 'Id', 'CpuPercent', 'MemoryResident', 'ThreadCount', 'User', 'Status' -Force -ErrorAction SilentlyContinue
