function Get-Files {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Path = '.',

        [Parameter()]
        [switch]$Recurse,

        [Parameter()]
        [int]$Depth,

        [Parameter()]
        [string]$Filter,

        [Parameter()]
        [string[]]$Include,

        [Parameter()]
        [string[]]$Exclude,

        [Parameter()]
        [switch]$Hidden,

        [Parameter()]
        [ValidateSet('Name','Size','Modified','Created','Extension','Type')]
        [string]$Sort = 'Name',

        [Parameter()]
        [switch]$Descending,

        [Parameter()]
        [switch]$GitStatus
    )

    $svc = $global:__BeagleFileSystemService
    $ct = [System.Threading.CancellationToken]::None

    $sortField = [BeagleTerm.PowerShell.FileSystem.FileSortField]$Sort

    $depthVal = $null
    if ($PSBoundParameters.ContainsKey('Depth')) {
        $depthVal = [Nullable[int]]$Depth
    }

    $includeArr = $null
    if ($Include) { $includeArr = $Include }
    $excludeArr = $null
    if ($Exclude) { $excludeArr = $Exclude }

    $results = $svc.GetFilesAsync($Path, [bool]$Recurse, $depthVal, $Filter, $includeArr, $excludeArr, [bool]$Hidden, $sortField, [bool]$Descending, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleFileEntry'
            Name = $entry.Name
            FullPath = $entry.FullPath
            Size = $entry.Size
            SizeHuman = $entry.SizeHuman
            Modified = $entry.Modified
            Created = $entry.Created
            Extension = $entry.Extension
            MimeType = $entry.MimeType
            IsDirectory = $entry.IsDirectory
            IsSymlink = $entry.IsSymlink
            LinkTarget = $entry.LinkTarget
            IsHidden = $entry.IsHidden
            Permissions = $entry.Permissions
            __BeagleWidget = 'fileGrid'
        }
        $obj
    }
}
Set-Alias -Name lx -Value Get-Files -Scope Global

function Find-Files {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Path = '.',

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [string]$Regex,

        [Parameter()]
        [string]$Extension,

        [Parameter()]
        [string]$Content,

        [Parameter()]
        [Nullable[long]]$MinSize,

        [Parameter()]
        [Nullable[long]]$MaxSize,

        [Parameter()]
        [Nullable[DateTime]]$ModifiedAfter,

        [Parameter()]
        [Nullable[DateTime]]$ModifiedBefore,

        [Parameter()]
        [ValidateSet('Any','File','Directory','Symlink')]
        [string]$Type = 'Any'
    )

    $svc = $global:__BeagleFileSystemService
    $ct = [System.Threading.CancellationToken]::None

    $typeEnum = [BeagleTerm.PowerShell.FileSystem.FileSearchType]$Type

    $results = $svc.FindFilesAsync($Path, $Name, $Regex, $Extension, $Content, $MinSize, $MaxSize, $ModifiedAfter, $ModifiedBefore, $typeEnum, $ct).GetAwaiter().GetResult()

    foreach ($r in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleFileSearchResult'
            Name = $r.Entry.Name
            FullPath = $r.Entry.FullPath
            Size = $r.Entry.Size
            SizeHuman = $r.Entry.SizeHuman
            Modified = $r.Entry.Modified
            Extension = $r.Entry.Extension
            IsDirectory = $r.Entry.IsDirectory
            MatchLine = $r.MatchLine
            MatchLineNumber = $r.MatchLineNumber
            __BeagleWidget = 'fileGrid'
        }
        $obj
    }
}
Set-Alias -Name ff -Value Find-Files -Scope Global

function Measure-DiskUsage {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Path = '.',

        [Parameter()]
        [int]$Depth = 3,

        [Parameter()]
        [long]$MinSize = 0,

        [Parameter()]
        [string]$ExcludePattern
    )

    $svc = $global:__BeagleFileSystemService
    $ct = [System.Threading.CancellationToken]::None

    $results = $svc.MeasureDiskUsageAsync($Path, $Depth, $MinSize, $ExcludePattern, $ct).GetAwaiter().GetResult()

    foreach ($entry in $results) {
        $obj = [PSCustomObject]@{
            PSTypeName = 'BeagleDiskUsageEntry'
            Name = $entry.Name
            Path = $entry.Path
            Size = $entry.Size
            SizeHuman = $entry.SizeHuman
            FileCount = $entry.FileCount
            DirectoryCount = $entry.DirectoryCount
            Depth = $entry.Depth
            __BeagleWidget = 'fileGrid'
        }
        $obj
    }
}
Set-Alias -Name 'du+' -Value Measure-DiskUsage -Scope Global

Update-TypeData -TypeName 'BeagleFileEntry' -DefaultDisplayPropertySet 'Name', 'SizeHuman', 'Modified', 'Extension', 'Permissions' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleFileSearchResult' -DefaultDisplayPropertySet 'Name', 'SizeHuman', 'Modified', 'MatchLine', 'MatchLineNumber' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleDiskUsageEntry' -DefaultDisplayPropertySet 'Name', 'SizeHuman', 'FileCount', 'DirectoryCount' -Force -ErrorAction SilentlyContinue
