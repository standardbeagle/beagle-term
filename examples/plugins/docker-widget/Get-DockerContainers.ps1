function Get-DockerContainers {
    <#
    .SYNOPSIS
        Returns Docker container status as a BeagleTerm widget object.

    .DESCRIPTION
        Queries Docker for running and stopped containers, returning a
        PSCustomObject with __BeagleWidget set to 'dockerContainer' so
        BeagleTerm renders it with the Docker Container Widget plugin.

        In this example, mock data is returned for demonstration purposes.
        Replace the mock data section with actual Docker CLI calls for
        production use.

    .EXAMPLE
        Get-DockerContainers

        Returns container data that BeagleTerm renders as an interactive widget.

    .NOTES
        Requires the docker-container-widget plugin installed in
        ~/.beagleterm/plugins/docker-container-widget/
    #>
    [CmdletBinding()]
    param()

    # In production, replace this block with:
    #   $raw = docker ps -a --format '{{json .}}' | ConvertFrom-Json
    #   $containers = $raw | ForEach-Object {
    #       @{
    #           Name    = $_.Names
    #           Image   = $_.Image
    #           Status  = if ($_.State -eq 'running') { 'running' } else { 'stopped' }
    #           Ports   = $_.Ports
    #           Created = $_.RunningFor
    #       }
    #   }

    $containers = @(
        @{
            Name    = 'web-app'
            Image   = 'nginx:latest'
            Status  = 'running'
            Ports   = '80:80'
            Created = '2 hours ago'
        }
        @{
            Name    = 'db'
            Image   = 'postgres:16'
            Status  = 'running'
            Ports   = '5432:5432'
            Created = '3 hours ago'
        }
        @{
            Name    = 'redis-cache'
            Image   = 'redis:7'
            Status  = 'stopped'
            Ports   = ''
            Created = '1 day ago'
        }
    )

    [PSCustomObject]@{
        PSTypeName     = 'BeagleDockerContainers'
        __BeagleWidget = 'dockerContainer'
        Containers     = $containers
    }
}
