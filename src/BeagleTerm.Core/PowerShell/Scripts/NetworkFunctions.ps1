function Get-NetworkConnection {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$State,

        [Parameter()]
        [string]$Protocol,

        [Parameter()]
        [string]$Process,

        [Parameter()]
        [Nullable[int]]$Port,

        [Parameter()]
        [ValidateSet('LocalAddress','RemoteAddress','Protocol','State','Process','Port')]
        [string]$Sort = 'LocalAddress',

        [Parameter()]
        [switch]$Descending
    )

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $sortField = [BeagleTerm.PowerShell.Network.NetworkSortField]$Sort

    $stateVal = $null
    if ($PSBoundParameters.ContainsKey('State')) { $stateVal = $State }
    $protoVal = $null
    if ($PSBoundParameters.ContainsKey('Protocol')) { $protoVal = $Protocol }
    $procVal = $null
    if ($PSBoundParameters.ContainsKey('Process')) { $procVal = $Process }
    $portVal = $null
    if ($PSBoundParameters.ContainsKey('Port')) { $portVal = [Nullable[int]]$Port }

    $results = $svc.GetConnectionsAsync($stateVal, $protoVal, $procVal, $portVal, $sortField, [bool]$Descending, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleConnectionEntry'
            Protocol = $entry.Protocol.ToString()
            LocalAddress = $entry.LocalAddress
            LocalPort = $entry.LocalPort
            RemoteAddress = $entry.RemoteAddress
            RemotePort = $entry.RemotePort
            State = $entry.State.ToString()
            ProcessId = $entry.ProcessId
            ProcessName = $entry.ProcessName
            __BeagleWidget = 'networkGrid'
        }
        $obj
    }
}

function Get-NetworkListener {
    [CmdletBinding()]
    param(
        [Parameter()]
        [Nullable[int]]$Port,

        [Parameter()]
        [string]$Protocol,

        [Parameter()]
        [string]$Process
    )

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $portVal = $null
    if ($PSBoundParameters.ContainsKey('Port')) { $portVal = [Nullable[int]]$Port }
    $protoVal = $null
    if ($PSBoundParameters.ContainsKey('Protocol')) { $protoVal = $Protocol }
    $procVal = $null
    if ($PSBoundParameters.ContainsKey('Process')) { $procVal = $Process }

    $results = $svc.GetListenersAsync($portVal, $protoVal, $procVal, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleListenerEntry'
            Protocol = $entry.Protocol.ToString()
            Address = $entry.Address
            Port = $entry.Port
            ProcessId = $entry.ProcessId
            ProcessName = $entry.ProcessName
            ServiceName = $entry.ServiceName
            __BeagleWidget = 'networkGrid'
        }
        $obj
    }
}

function Get-NetworkInterface {
    [CmdletBinding()]
    param()

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $results = $svc.GetInterfacesAsync($ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleInterfaceEntry'
            Name = $entry.Name
            MacAddress = $entry.MacAddress
            IPv4Address = $entry.IPv4Address
            IPv6Address = $entry.IPv6Address
            Speed = $entry.Speed
            Mtu = $entry.Mtu
            BytesSent = $entry.BytesSent
            BytesReceived = $entry.BytesReceived
            PacketsSent = $entry.PacketsSent
            PacketsReceived = $entry.PacketsReceived
            ErrorsIn = $entry.ErrorsIn
            ErrorsOut = $entry.ErrorsOut
            DropsIn = $entry.DropsIn
            DropsOut = $entry.DropsOut
            IsUp = $entry.IsUp
            MediaType = $entry.MediaType
            __BeagleWidget = 'networkGrid'
        }
        $obj
    }
}

function Test-Connection+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Target,

        [Parameter()]
        [int]$Count = 4,

        [Parameter()]
        [int]$Timeout = 5000,

        [Parameter()]
        [int]$Size = 32
    )

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $results = $svc.TestConnectionAsync($Target, $Count, $Timeout, $Size, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeaglePingResult'
            Target = $entry.Target
            Address = $entry.Address
            RoundtripMs = $entry.RoundtripMs
            Ttl = $entry.Ttl
            Success = $entry.Success
            Sequence = $entry.Sequence
            PacketSize = $entry.PacketSize
            __BeagleWidget = 'networkGrid'
        }
        $obj
    }
}

function Trace-Route+ {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Target,

        [Parameter()]
        [int]$MaxHops = 30,

        [Parameter()]
        [int]$Timeout = 5000
    )

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $results = $svc.TraceRouteAsync($Target, $MaxHops, $Timeout, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleTraceHop'
            HopNumber = $entry.HopNumber
            Address = $entry.Address
            Hostname = $entry.Hostname
            RoundtripMs = $entry.RoundtripMs
            TimedOut = $entry.TimedOut
            __BeagleWidget = 'networkGrid'
        }
        $obj
    }
}

function Test-Port {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Host,

        [Parameter(Mandatory=$true, Position=1)]
        [int]$Port,

        [Parameter()]
        [string]$Protocol = 'tcp',

        [Parameter()]
        [int]$Timeout = 5000
    )

    $svc = $global:__BeagleNetworkService
    $ct = [System.Threading.CancellationToken]::None

    $result = $svc.TestPortAsync($Host, $Port, $Protocol, $Timeout, $ct).GetAwaiter().GetResult()

    $obj = [PSCustomObject]@{
        PSTypeName = 'BeaglePortTestResult'
        Host = $result.Host
        Port = $result.Port
        IsOpen = $result.IsOpen
        Protocol = $result.Protocol
        ServiceName = $result.ServiceName
        ResponseTimeMs = $result.ResponseTimeMs
        __BeagleWidget = 'networkGrid'
    }
    $obj
}

Set-Alias -Name netcon -Value Get-NetworkConnection -Scope Global
Set-Alias -Name netlsn -Value Get-NetworkListener -Scope Global
Set-Alias -Name netif -Value Get-NetworkInterface -Scope Global
Set-Alias -Name 'ping+' -Value 'Test-Connection+' -Scope Global
Set-Alias -Name 'tracert+' -Value 'Trace-Route+' -Scope Global
Set-Alias -Name tport -Value Test-Port -Scope Global

Update-TypeData -TypeName 'BeagleConnectionEntry' -DefaultDisplayPropertySet 'Protocol', 'LocalAddress', 'LocalPort', 'RemoteAddress', 'RemotePort', 'State', 'ProcessName' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleListenerEntry' -DefaultDisplayPropertySet 'Protocol', 'Address', 'Port', 'ProcessName', 'ServiceName' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleInterfaceEntry' -DefaultDisplayPropertySet 'Name', 'IPv4Address', 'MacAddress', 'Speed', 'BytesSent', 'BytesReceived', 'IsUp' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeaglePingResult' -DefaultDisplayPropertySet 'Sequence', 'Target', 'Address', 'RoundtripMs', 'Ttl', 'Success' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleTraceHop' -DefaultDisplayPropertySet 'HopNumber', 'Address', 'Hostname', 'RoundtripMs', 'TimedOut' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeaglePortTestResult' -DefaultDisplayPropertySet 'Host', 'Port', 'IsOpen', 'Protocol', 'ServiceName', 'ResponseTimeMs' -Force -ErrorAction SilentlyContinue
