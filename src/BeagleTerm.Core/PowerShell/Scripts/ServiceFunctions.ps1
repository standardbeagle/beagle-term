function Get-Service+ {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Name,

        [Parameter()]
        [ValidateSet('Running','Stopped','Starting','Stopping','Degraded','Unknown')]
        [string]$Status,

        [Parameter()]
        [ValidateSet('Name','Status','StartType','Memory','Cpu','Uptime')]
        [string]$Sort = 'Name',

        [Parameter()]
        [switch]$Descending
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $sortField = [BeagleTerm.PowerShell.ServiceMgmt.ServiceSortField]$Sort

    $nameVal = $null
    if ($PSBoundParameters.ContainsKey('Name')) { $nameVal = $Name }
    $statusVal = $null
    if ($PSBoundParameters.ContainsKey('Status')) {
        $statusVal = [Nullable[BeagleTerm.PowerShell.ServiceMgmt.ServiceStatus]]([BeagleTerm.PowerShell.ServiceMgmt.ServiceStatus]$Status)
    }

    $results = $svc.GetServicesAsync($nameVal, $statusVal, $sortField, [bool]$Descending, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleServiceEntry'
            Name = $entry.Name
            DisplayName = $entry.DisplayName
            Status = $entry.Status.ToString()
            StartType = $entry.StartType.ToString()
            Target = $entry.Target.ToString()
            Pid = $entry.Pid
            Uptime = $entry.Uptime
            MemoryBytes = $entry.MemoryBytes
            CpuPercent = $entry.CpuPercent
            Ports = $entry.Ports
            Description = $entry.Description
            User = $entry.User
            ExecStart = $entry.ExecStart
            RestartCount = $entry.RestartCount
            HealthStatus = $entry.HealthStatus
            __BeagleWidget = 'serviceGrid'
        }
        $obj
    }
}

function Start-Service+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $success = $svc.StartServiceAsync($Name, $true, 30, $ct).GetAwaiter().GetResult()

    if ($success) {
        [PSCustomObject]@{ Success = $true; Message = "Service '$Name' started successfully." }
    } else {
        [PSCustomObject]@{ Success = $false; Message = "Failed to start service '$Name'." }
    }
}

function Stop-Service+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [switch]$Force
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $success = $svc.StopServiceAsync($Name, [bool]$Force, $ct).GetAwaiter().GetResult()

    if ($success) {
        [PSCustomObject]@{ Success = $true; Message = "Service '$Name' stopped successfully." }
    } else {
        [PSCustomObject]@{ Success = $false; Message = "Failed to stop service '$Name'." }
    }
}

function Restart-Service+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $success = $svc.RestartServiceAsync($Name, $ct).GetAwaiter().GetResult()

    if ($success) {
        [PSCustomObject]@{ Success = $true; Message = "Service '$Name' restarted successfully." }
    } else {
        [PSCustomObject]@{ Success = $false; Message = "Failed to restart service '$Name'." }
    }
}

function Get-ServiceLog {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [int]$Lines = 50,

        [Parameter()]
        [string]$Level,

        [Parameter()]
        [string]$Grep
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $levelVal = $null
    if ($PSBoundParameters.ContainsKey('Level')) { $levelVal = $Level }
    $grepVal = $null
    if ($PSBoundParameters.ContainsKey('Grep')) { $grepVal = $Grep }

    $results = $svc.GetServiceLogsAsync($Name, $Lines, $levelVal, $grepVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleServiceLog'
            Timestamp = $entry.Timestamp.ToString('yyyy-MM-dd HH:mm:ss')
            Level = $entry.Level
            Message = $entry.Message
            Unit = $entry.Unit
            __BeagleWidget = 'serviceGrid'
        }
        $obj
    }
}

function Get-ServiceConfig {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleServiceMgmtService
    $ct = [System.Threading.CancellationToken]::None

    $svc.GetServiceConfigAsync($Name, $ct).GetAwaiter().GetResult()
}

Set-Alias -Name gsvc -Value Get-Service+ -Scope Global
Set-Alias -Name svclog -Value Get-ServiceLog -Scope Global

Update-TypeData -TypeName 'BeagleServiceEntry' -DefaultDisplayPropertySet 'Name', 'Status', 'StartType', 'CpuPercent', 'MemoryBytes', 'Pid', 'User' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleServiceLog' -DefaultDisplayPropertySet 'Timestamp', 'Level', 'Message', 'Unit' -Force -ErrorAction SilentlyContinue
