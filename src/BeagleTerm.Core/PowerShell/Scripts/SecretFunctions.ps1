function Get-BeagleSecret {
    <#
    .SYNOPSIS
    A key the user stored in BeagleTerm (Settings > Secrets) and allowed on this host.

    .DESCRIPTION
    With no name, lists what this host holds (names and variables, never values). With a name -
    the secret's own name or the variable it is set as - returns its value as a SecureString, or
    as text with -AsPlainText. Output shown in BeagleTerm is masked as <secret:NAME> either way.
    To run a program with keys in its environment, use: beaglectl secret run NAME -- program

    .EXAMPLE
    $headers = @{ Authorization = "Bearer $(Get-BeagleSecret GITHUB_TOKEN -AsPlainText)" }
    #>
    [CmdletBinding()]
    param(
        [Parameter(Position = 0)]
        [ArgumentCompleter({
            param($cmd, $param, $word)
            $global:__BeagleSecretService.List() |
                ForEach-Object { $_.Name; if ($_.Variable -ne $_.Name) { $_.Variable } } |
                Where-Object { $_ -like "$word*" } | Sort-Object -Unique
        })]
        [string]$Name,

        [Parameter()]
        [switch]$AsPlainText
    )

    $svc = $global:__BeagleSecretService
    if (-not $Name) { return $svc.List() }

    $value = $svc.GetValue($Name)
    if ($null -eq $value) {
        $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
            [System.Collections.Generic.KeyNotFoundException]::new(
                "Secret '$Name' is not held on this host. Add it, or allow it for this host, in BeagleTerm: Settings > Secrets."),
            'BeagleSecretNotHeld',
            [System.Management.Automation.ErrorCategory]::ObjectNotFound,
            $Name))
        return
    }
    if ($AsPlainText) { return $value }
    ConvertTo-SecureString -String $value -AsPlainText -Force
}
