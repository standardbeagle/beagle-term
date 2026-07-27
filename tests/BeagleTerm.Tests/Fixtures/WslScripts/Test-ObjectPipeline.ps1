# Test-ObjectPipeline.ps1
# Verifies rich object serialization through the pipeline.
# Uses cross-platform cmdlets that produce typed objects with known properties.

# Get-ChildItem on the script's own directory produces FileInfo/DirectoryInfo objects
# with predictable TypeName and properties (Name, Length, etc.)
$scriptDir = $PSScriptRoot
if (-not $scriptDir) { $scriptDir = (Get-Location).Path }

Get-ChildItem -Path $scriptDir -File | Select-Object Name, Length

# Hashtable converted to PSCustomObject -- verifies custom object serialization
[PSCustomObject]@{
    Label  = 'test-object'
    Value  = 100
    Active = $true
}

# Get-Item on root -- cross-platform, always exists, produces DirectoryInfo
Get-Item /

# Array output -- verifies pipeline handles multiple objects
1..3 | ForEach-Object { [PSCustomObject]@{ Index = $_; Square = $_ * $_ } }
