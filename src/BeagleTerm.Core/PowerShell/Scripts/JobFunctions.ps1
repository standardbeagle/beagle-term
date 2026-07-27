function Start-Job {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [ScriptBlock]$ScriptBlock,

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [hashtable]$ArgumentList
    )

    $manager = $global:__BeagleJobManager
    if ($null -eq $manager) {
        throw 'Job manager not available'
    }

    $script = $ScriptBlock.ToString()
    $job = $manager.StartJob($script, $Name)

    # Return a PSCustomObject that mimics a Job object
    [PSCustomObject]@{
        PSTypeName = 'BeagleJob'
        Id = $job.Id
        InstanceId = $job.InstanceId
        Name = $job.Name
        State = $job.State.ToString()
        HasMoreData = $job.HasMoreData
        Command = $job.Command
        PSBeginTime = $job.StartTime
        PSEndTime = $job.EndTime
    }
}

function Get-Job {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [int[]]$Id,

        [Parameter()]
        [string]$Name,

        [Parameter()]
        [string]$State
    )

    $manager = $global:__BeagleJobManager
    if ($null -eq $manager) {
        throw 'Job manager not available'
    }

    $jobs = $manager.GetJobs()

    if ($Id) {
        $jobs = $jobs | Where-Object { $_.Id -in $Id }
    }
    if ($Name) {
        $jobs = $jobs | Where-Object { $_.Name -like $Name }
    }
    if ($State) {
        $jobs = $jobs | Where-Object { $_.State.ToString() -eq $State }
    }

    foreach ($job in $jobs) {
        [PSCustomObject]@{
            PSTypeName = 'BeagleJob'
            Id = $job.Id
            InstanceId = $job.InstanceId
            Name = $job.Name
            State = $job.State.ToString()
            HasMoreData = $job.HasMoreData
            Command = $job.Command
            PSBeginTime = $job.StartTime
            PSEndTime = $job.EndTime
        }
    }
}

function Receive-Job {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)]
        [int]$Id,

        [Parameter()]
        [switch]$Keep,

        [Parameter()]
        [switch]$Wait
    )

    process {
        $manager = $global:__BeagleJobManager
        if ($null -eq $manager) {
            throw 'Job manager not available'
        }

        if ($Wait) {
            $null = $manager.WaitJob($Id, -1).GetAwaiter().GetResult()
        }

        $output = $manager.ReceiveJob($Id, $Keep.IsPresent)
        if ($null -eq $output) {
            Write-Error "Job with ID $Id not found"
            return
        }

        # A job that outran its retention cap returns only the retained head. Say so on the
        # warning stream — silently handing back partial output as if it were complete is the
        # one thing a bounded queue must never do.
        if ($output.DroppedCount -gt 0) {
            Write-Warning ("Job {0} exceeded its output limit; {1} later entries were discarded. This output is incomplete." -f $Id, $output.DroppedCount)
        }

        # Output errors as error records
        foreach ($err in $output.Errors) {
            Write-Error $err
        }

        # Output warnings
        foreach ($warn in $output.Warnings) {
            Write-Warning $warn
        }

        # Output the actual output
        foreach ($item in $output.Output) {
            $item
        }
    }
}

function Stop-Job {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)]
        [int]$Id
    )

    process {
        $manager = $global:__BeagleJobManager
        if ($null -eq $manager) {
            throw 'Job manager not available'
        }

        $result = $manager.StopJob($Id)
        if (-not $result) {
            Write-Error "Failed to stop job with ID $Id"
        }
    }
}

function Remove-Job {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)]
        [int]$Id,

        [Parameter()]
        [switch]$Force
    )

    process {
        $manager = $global:__BeagleJobManager
        if ($null -eq $manager) {
            throw 'Job manager not available'
        }

        $result = $manager.RemoveJob($Id, $Force.IsPresent)
        if (-not $result) {
            Write-Error "Failed to remove job with ID $Id. Use -Force to remove running jobs."
        }
    }
}

function Wait-Job {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)]
        [int]$Id,

        [Parameter()]
        [int]$Timeout = -1
    )

    process {
        $manager = $global:__BeagleJobManager
        if ($null -eq $manager) {
            throw 'Job manager not available'
        }

        $job = $manager.WaitJob($Id, $Timeout * 1000).GetAwaiter().GetResult()
        if ($null -eq $job) {
            Write-Error "Job with ID $Id not found"
            return
        }

        [PSCustomObject]@{
            PSTypeName = 'BeagleJob'
            Id = $job.Id
            InstanceId = $job.InstanceId
            Name = $job.Name
            State = $job.State.ToString()
            HasMoreData = $job.HasMoreData
            Command = $job.Command
            PSBeginTime = $job.StartTime
            PSEndTime = $job.EndTime
        }
    }
}

# Set up default display properties for BeagleJob type
Update-TypeData -TypeName 'BeagleJob' -DefaultDisplayPropertySet 'Id', 'Name', 'State', 'HasMoreData', 'Command' -Force -ErrorAction SilentlyContinue
