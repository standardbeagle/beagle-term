function New-DbConnection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        # Only SQLite is implemented (DbService rejects the rest); widen this with the provider.
        [ValidateSet('SQLite')]
        [string]$Provider = 'SQLite',

        [Parameter()]
        [string]$ConnectionString,

        [Parameter()]
        [string]$Server,

        [Parameter()]
        [string]$Database,

        [Parameter()]
        [int]$Port,

        [Parameter()]
        [string]$Username,

        [Parameter()]
        [string]$Password,

        [Parameter()]
        [switch]$Encrypt,

        [Parameter()]
        [int]$Timeout = 30
    )

    $svc = $global:__BeagleDbService

    $providerEnum = [BeagleTerm.PowerShell.Data.DbProvider]$Provider

    $connStr = $ConnectionString
    if (-not $connStr) {
        switch ($providerEnum) {
            ([BeagleTerm.PowerShell.Data.DbProvider]::SQLite) {
                $connStr = "Data Source=$Database"
            }
            default {
                Write-Error "ConnectionString is required for $Provider"
                return
            }
        }
    }

    $config = [BeagleTerm.PowerShell.Data.DbConnectionConfig]@{
        Provider = $providerEnum
        ConnectionString = $connStr
        Server = $Server
        Database = $Database
        Port = if ($PSBoundParameters.ContainsKey('Port')) { $Port } else { $null }
        Username = $Username
        Password = $Password
        Encrypt = [bool]$Encrypt
        TimeoutSeconds = $Timeout
    }

    $session = $svc.CreateConnectionAsync($Name, $config, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()

    [PSCustomObject]@{
        PSTypeName = 'BeagleDbSession'
        Name = $session.Name
        Provider = $session.Config.Provider.ToString()
        Database = $session.Config.Database
        Server = $session.Config.Server
        IsConnected = $session.IsConnected
        ServerVersion = $session.ServerVersion
        Created = $session.Created
    }
}

function Get-DbConnection {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleDbService

    if ($PSBoundParameters.ContainsKey('Name')) {
        $session = $svc.GetConnection($Name)
        if (-not $session) {
            Write-Error "Connection '$Name' not found"
            return
        }
        [PSCustomObject]@{
            PSTypeName = 'BeagleDbSession'
            Name = $session.Name
            Provider = $session.Config.Provider.ToString()
            Database = $session.Config.Database
            Server = $session.Config.Server
            IsConnected = $session.IsConnected
            ServerVersion = $session.ServerVersion
            Created = $session.Created
        }
    } else {
        foreach ($session in $svc.GetAllConnections()) {
            [PSCustomObject]@{
                PSTypeName = 'BeagleDbSession'
                Name = $session.Name
                Provider = $session.Config.Provider.ToString()
                Database = $session.Config.Database
                Server = $session.Config.Server
                IsConnected = $session.IsConnected
                ServerVersion = $session.ServerVersion
                Created = $session.Created
            }
        }
    }
}

function Set-DbConnection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleDbService
    if (-not $svc.SetActiveConnection($Name)) {
        Write-Error "Connection '$Name' not found"
    }
}

function Remove-DbConnection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleDbService
    $svc.RemoveConnection($Name)
}

function Invoke-Sql {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Query,

        [Parameter()]
        [hashtable]$Parameters,

        [Parameter()]
        [string]$Connection,

        [Parameter()]
        [switch]$NonQuery,

        [Parameter()]
        [int]$Timeout
    )

    $svc = $global:__BeagleDbService

    $connName = if ($PSBoundParameters.ContainsKey('Connection')) { $Connection } else { $svc.GetActiveConnection() }
    if (-not $connName) {
        Write-Error 'No active connection. Use New-DbConnection or Set-DbConnection first.'
        return
    }

    $params = $null
    if ($Parameters) {
        $params = [System.Collections.Generic.Dictionary[string,object]]::new()
        foreach ($key in $Parameters.Keys) {
            $params[$key] = $Parameters[$key]
        }
    }

    $result = $null
    $timeoutArg = if ($PSBoundParameters.ContainsKey('Timeout')) { $Timeout } else { $null }
    if ($NonQuery) {
        $result = $svc.ExecuteNonQueryAsync($connName, $Query, $params, [System.Threading.CancellationToken]::None, $timeoutArg).GetAwaiter().GetResult()
    } else {
        $result = $svc.ExecuteQueryAsync($connName, $Query, $params, [System.Threading.CancellationToken]::None, $timeoutArg).GetAwaiter().GetResult()
    }

    if ($result.Error) {
        Write-Error $result.Error
    }
    if ($result.Truncated) {
        Write-Warning $result.TruncationReason
    }

    $colInfos = @()
    foreach ($col in $result.Columns) {
        $colInfos += [PSCustomObject]@{
            Name = $col.Name
            DataType = $col.DataType
            IsNullable = $col.IsNullable
            IsPrimaryKey = $col.IsPrimaryKey
        }
    }

    $rowData = @()
    foreach ($row in $result.Rows) {
        $rowObj = @{}
        foreach ($key in $row.Keys) {
            $rowObj[$key] = $row[$key]
        }
        $rowData += $rowObj
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleDbQueryResult'
        __BeagleWidget = 'dbResultGrid'
        Columns = $colInfos
        Rows = $rowData
        RowCount = $result.RowCount
        Truncated = $result.Truncated
        AffectedRows = $result.AffectedRows
        ExecutionTime = $result.ExecutionTime.TotalMilliseconds.ToString('F1')
        Query = $result.Query
        IsNonQuery = $result.IsNonQuery
        Error = $result.Error
    }
}

function Get-DbSchema {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Connection
    )

    $svc = $global:__BeagleDbService

    $connName = if ($PSBoundParameters.ContainsKey('Connection')) { $Connection } else { $svc.GetActiveConnection() }
    if (-not $connName) {
        Write-Error 'No active connection. Use New-DbConnection or Set-DbConnection first.'
        return
    }

    $tables = $svc.GetTablesAsync($connName, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()

    foreach ($tbl in $tables) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleDbTable'
            Name = $tbl.Name
            Schema = $tbl.Schema
            TableType = $tbl.TableType
            ColumnCount = $tbl.Columns.Count
            RowCount = $tbl.RowCount
        }
    }
}

function Get-DbTable {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter()]
        [string]$Connection
    )

    $svc = $global:__BeagleDbService

    $connName = if ($PSBoundParameters.ContainsKey('Connection')) { $Connection } else { $svc.GetActiveConnection() }
    if (-not $connName) {
        Write-Error 'No active connection. Use New-DbConnection or Set-DbConnection first.'
        return
    }

    $detail = $svc.GetTableDetailAsync($connName, $Name, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if (-not $detail) {
        Write-Error "Table '$Name' not found"
        return
    }

    $colInfos = @()
    foreach ($col in $detail.Columns) {
        $colInfos += [PSCustomObject]@{
            Name = $col.Name
            DataType = $col.DataType
            IsNullable = $col.IsNullable
            IsPrimaryKey = $col.IsPrimaryKey
            IsAutoIncrement = $col.IsAutoIncrement
            DefaultValue = $col.DefaultValue
            MaxLength = $col.MaxLength
            OrdinalPosition = $col.OrdinalPosition
        }
    }

    $indexes = $svc.GetIndexesAsync($connName, $Name, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $indexInfos = @()
    foreach ($idx in $indexes) {
        $indexInfos += [PSCustomObject]@{
            Name = $idx.Name
            IsUnique = $idx.IsUnique
            IsPrimaryKey = $idx.IsPrimaryKey
            Columns = ($idx.Columns -join ', ')
        }
    }

    $fkeys = $svc.GetForeignKeysAsync($connName, $Name, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $fkInfos = @()
    foreach ($fk in $fkeys) {
        $fkInfos += [PSCustomObject]@{
            Name = $fk.Name
            Column = $fk.ColumnName
            ReferencedTable = $fk.ReferencedTable
            ReferencedColumn = $fk.ReferencedColumn
        }
    }

    [PSCustomObject]@{
        PSTypeName = 'BeagleDbTable'
        Name = $detail.Name
        Schema = $detail.Schema
        TableType = $detail.TableType
        ColumnCount = $detail.Columns.Count
        RowCount = $detail.RowCount
        Columns = $colInfos
        Indexes = $indexInfos
        ForeignKeys = $fkInfos
    }
}

function Disconnect-Db {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleDbService

    $connName = if ($PSBoundParameters.ContainsKey('Name')) { $Name } else { $svc.GetActiveConnection() }
    if (-not $connName) {
        Write-Error 'No active connection to disconnect.'
        return
    }

    $svc.RemoveConnection($connName)
}

Update-TypeData -TypeName 'BeagleDbSession' -DefaultDisplayPropertySet 'Name', 'Provider', 'Database', 'IsConnected', 'ServerVersion' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleDbQueryResult' -DefaultDisplayPropertySet 'RowCount', 'AffectedRows', 'ExecutionTime', 'Query' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleDbTable' -DefaultDisplayPropertySet 'Name', 'Schema', 'TableType', 'ColumnCount', 'RowCount' -Force -ErrorAction SilentlyContinue
