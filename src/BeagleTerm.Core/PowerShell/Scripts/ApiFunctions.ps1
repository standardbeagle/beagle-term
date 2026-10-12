function New-ApiSession {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name,

        [Parameter(Mandatory=$true, Position=1)]
        [string]$BaseUrl,

        [Parameter()]
        [ValidateSet('None','Bearer','Basic','ApiKey')]
        [string]$Auth = 'None',

        [Parameter()]
        [string]$Token,

        [Parameter()]
        [string]$Username,

        [Parameter()]
        [string]$Password,

        [Parameter()]
        [string]$ApiKeyName,

        [Parameter()]
        [string]$ApiKeyValue,

        [Parameter()]
        [ValidateSet('Header','Query')]
        [string]$ApiKeyLocation = 'Header',

        [Parameter()]
        [hashtable]$DefaultHeaders
    )

    $svc = $global:__BeagleApiService

    $authConfig = $null
    switch ($Auth) {
        'Bearer' {
            $authConfig = [BeagleTerm.PowerShell.Api.ApiAuthConfig]@{
                Strategy = [BeagleTerm.PowerShell.Api.ApiAuthStrategy]::Bearer
                Token = $Token
            }
        }
        'Basic' {
            $authConfig = [BeagleTerm.PowerShell.Api.ApiAuthConfig]@{
                Strategy = [BeagleTerm.PowerShell.Api.ApiAuthStrategy]::Basic
                Username = $Username
                Password = $Password
            }
        }
        'ApiKey' {
            $location = if ($ApiKeyLocation -eq 'Query') {
                [BeagleTerm.PowerShell.Api.ApiKeyLocation]::Query
            } else {
                [BeagleTerm.PowerShell.Api.ApiKeyLocation]::Header
            }
            $authConfig = [BeagleTerm.PowerShell.Api.ApiAuthConfig]@{
                Strategy = [BeagleTerm.PowerShell.Api.ApiAuthStrategy]::ApiKey
                ApiKeyName = $ApiKeyName
                ApiKeyValue = $ApiKeyValue
                ApiKeyLocation = $location
            }
        }
        default {
            $authConfig = [BeagleTerm.PowerShell.Api.ApiAuthConfig]@{
                Strategy = [BeagleTerm.PowerShell.Api.ApiAuthStrategy]::None
            }
        }
    }

    $headers = $null
    if ($DefaultHeaders) {
        $headers = [System.Collections.Generic.Dictionary[string,string]]::new()
        foreach ($key in $DefaultHeaders.Keys) {
            $headers[$key] = $DefaultHeaders[$key]
        }
    }

    $session = $svc.CreateSession($Name, $BaseUrl, $authConfig, $headers)

    [PSCustomObject]@{
        PSTypeName = 'BeagleApiSession'
        Name = $session.Name
        BaseUrl = $session.BaseUrl
        Auth = $session.Auth.Strategy.ToString()
        HeaderCount = $session.DefaultHeaders.Count
        Created = $session.Created
    }
}

function Get-ApiSession {
    [CmdletBinding()]
    param(
        [Parameter(Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleApiService

    if ($PSBoundParameters.ContainsKey('Name')) {
        $session = $svc.GetSession($Name)
        if (-not $session) {
            Write-Error "Session '$Name' not found"
            return
        }
        [PSCustomObject]@{
            PSTypeName = 'BeagleApiSession'
            Name = $session.Name
            BaseUrl = $session.BaseUrl
            Auth = if ($session.Auth) { $session.Auth.Strategy.ToString() } else { 'None' }
            HeaderCount = $session.DefaultHeaders.Count
            Created = $session.Created
        }
    } else {
        foreach ($session in $svc.GetAllSessions()) {
            [PSCustomObject]@{
                PSTypeName = 'BeagleApiSession'
                Name = $session.Name
                BaseUrl = $session.BaseUrl
                Auth = if ($session.Auth) { $session.Auth.Strategy.ToString() } else { 'None' }
                HeaderCount = $session.DefaultHeaders.Count
                Created = $session.Created
            }
        }
    }
}

function Set-ApiSession {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleApiService
    if (-not $svc.SetActiveSession($Name)) {
        Write-Error "Session '$Name' not found"
    }
}

function Remove-ApiSession {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Name
    )

    $svc = $global:__BeagleApiService
    if (-not $svc.RemoveSession($Name)) {
        Write-Error "Session '$Name' not found"
    }
}

function Invoke-Api {
    [CmdletBinding()]
    param(
        [Parameter()]
        [string]$Method = 'GET',

        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,

        [Parameter()]
        [string]$Body,

        [Parameter()]
        [hashtable]$Headers,

        [Parameter()]
        [string]$ContentType = 'application/json',

        [Parameter()]
        [string]$Session,

        # Send the session's auth and default headers to a URL on a different origin than the
        # session's base URL. Off by default: credentials stay with the API they were made for.
        [Parameter()]
        [switch]$AllowCrossOrigin,

        [Parameter()]
        [switch]$Raw
    )

    $svc = $global:__BeagleApiService

    $reqHeaders = [System.Collections.Generic.Dictionary[string,string]]::new()
    if ($Headers) {
        foreach ($key in $Headers.Keys) {
            $reqHeaders[$key] = $Headers[$key]
        }
    }

    $request = [BeagleTerm.PowerShell.Api.ApiRequest]@{
        Method = $Method
        Uri = $Uri
        Headers = $reqHeaders
        Body = $Body
        ContentType = $ContentType
        SessionName = if ($PSBoundParameters.ContainsKey('Session')) { $Session } else { $null }
        AllowCrossOriginCredentials = [bool]$AllowCrossOrigin
    }

    $response = $svc.SendAsync($request, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()

    if ($response.CredentialsWithheld) {
        Write-Warning "The session's credentials were not sent: $Uri is not on the session's origin. Use -AllowCrossOrigin to send them anyway."
    }

    if ($Raw) {
        $response.RawBody
        return
    }

    $duration = if ($response.Timing) { $response.Timing.Total.ToString() } else { '' }
    $method = if ($response.Request) { $response.Request.Method } else { $Method }
    $url = if ($response.Request) { $response.Request.Uri } else { $Uri }

    [PSCustomObject]@{
        PSTypeName = 'BeagleApiResponse'
        __BeagleWidget = 'apiResponse'
        StatusCode = $response.StatusCode
        StatusDescription = $response.StatusDescription
        Headers = $response.Headers
        Body = $response.Body
        RawBody = $response.RawBody
        ContentType = $response.ContentType
        ContentLength = $response.ContentLength
        Timing = $response.Timing
        Request = $response.Request
        Method = $method
        Url = $url
        Duration = $duration
    }
}

function Get-Api {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,
        [Parameter()] [string]$Body,
        [Parameter()] [hashtable]$Headers,
        [Parameter()] [string]$ContentType = 'application/json',
        [Parameter()] [string]$Session,
        [Parameter()] [switch]$AllowCrossOrigin,
        [Parameter()] [switch]$Raw
    )
    $params = @{ Method = 'GET'; Uri = $Uri; ContentType = $ContentType }
    if ($Body) { $params['Body'] = $Body }
    if ($Headers) { $params['Headers'] = $Headers }
    if ($Session) { $params['Session'] = $Session }
    if ($AllowCrossOrigin) { $params['AllowCrossOrigin'] = $true }
    if ($Raw) { $params['Raw'] = $true }
    Invoke-Api @params
}

function Post-Api {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,
        [Parameter(Position=1)] [string]$Body,
        [Parameter()] [hashtable]$Headers,
        [Parameter()] [string]$ContentType = 'application/json',
        [Parameter()] [string]$Session,
        [Parameter()] [switch]$AllowCrossOrigin,
        [Parameter()] [switch]$Raw
    )
    $params = @{ Method = 'POST'; Uri = $Uri; ContentType = $ContentType }
    if ($Body) { $params['Body'] = $Body }
    if ($Headers) { $params['Headers'] = $Headers }
    if ($Session) { $params['Session'] = $Session }
    if ($AllowCrossOrigin) { $params['AllowCrossOrigin'] = $true }
    if ($Raw) { $params['Raw'] = $true }
    Invoke-Api @params
}

function Put-Api {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,
        [Parameter(Position=1)] [string]$Body,
        [Parameter()] [hashtable]$Headers,
        [Parameter()] [string]$ContentType = 'application/json',
        [Parameter()] [string]$Session,
        [Parameter()] [switch]$AllowCrossOrigin,
        [Parameter()] [switch]$Raw
    )
    $params = @{ Method = 'PUT'; Uri = $Uri; ContentType = $ContentType }
    if ($Body) { $params['Body'] = $Body }
    if ($Headers) { $params['Headers'] = $Headers }
    if ($Session) { $params['Session'] = $Session }
    if ($AllowCrossOrigin) { $params['AllowCrossOrigin'] = $true }
    if ($Raw) { $params['Raw'] = $true }
    Invoke-Api @params
}

function Patch-Api {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,
        [Parameter(Position=1)] [string]$Body,
        [Parameter()] [hashtable]$Headers,
        [Parameter()] [string]$ContentType = 'application/json',
        [Parameter()] [string]$Session,
        [Parameter()] [switch]$AllowCrossOrigin,
        [Parameter()] [switch]$Raw
    )
    $params = @{ Method = 'PATCH'; Uri = $Uri; ContentType = $ContentType }
    if ($Body) { $params['Body'] = $Body }
    if ($Headers) { $params['Headers'] = $Headers }
    if ($Session) { $params['Session'] = $Session }
    if ($AllowCrossOrigin) { $params['AllowCrossOrigin'] = $true }
    if ($Raw) { $params['Raw'] = $true }
    Invoke-Api @params
}

function Delete-Api {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,
        [Parameter()] [string]$Body,
        [Parameter()] [hashtable]$Headers,
        [Parameter()] [string]$ContentType = 'application/json',
        [Parameter()] [string]$Session,
        [Parameter()] [switch]$AllowCrossOrigin,
        [Parameter()] [switch]$Raw
    )
    $params = @{ Method = 'DELETE'; Uri = $Uri; ContentType = $ContentType }
    if ($Body) { $params['Body'] = $Body }
    if ($Headers) { $params['Headers'] = $Headers }
    if ($Session) { $params['Session'] = $Session }
    if ($AllowCrossOrigin) { $params['AllowCrossOrigin'] = $true }
    if ($Raw) { $params['Raw'] = $true }
    Invoke-Api @params
}

function Get-ApiHistory {
    [CmdletBinding()]
    param(
        [Parameter()]
        [int]$Last = 20
    )

    $svc = $global:__BeagleApiService
    $entries = $svc.GetHistory($Last)

    foreach ($entry in $entries) {
        $duration = if ($entry.Response.Timing) { $entry.Response.Timing.Total.ToString() } else { '' }
        [PSCustomObject]@{
            PSTypeName = 'BeagleApiHistory'
            Id = $entry.Id
            Timestamp = $entry.Timestamp
            Method = $entry.Request.Method
            Url = $entry.Request.Uri
            StatusCode = $entry.Response.StatusCode
            Duration = $duration
        }
    }
}

function Test-ApiEndpoint {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$Uri,

        [Parameter()]
        [string]$Session,

        [Parameter()]
        [int]$ExpectStatus = 200
    )

    $svc = $global:__BeagleApiService

    $reqHeaders = [System.Collections.Generic.Dictionary[string,string]]::new()
    $request = [BeagleTerm.PowerShell.Api.ApiRequest]@{
        Method = 'GET'
        Uri = $Uri
        Headers = $reqHeaders
        SessionName = if ($PSBoundParameters.ContainsKey('Session')) { $Session } else { $null }
    }

    $response = $svc.SendAsync($request, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult()

    $duration = if ($response.Timing) { $response.Timing.Total.ToString() } else { '' }
    $bodyPreview = if ($response.RawBody -and $response.RawBody.Length -gt 200) {
        $response.RawBody.Substring(0, 200) + '...'
    } elseif ($response.RawBody) {
        $response.RawBody
    } else { '' }

    [PSCustomObject]@{
        PSTypeName = 'BeagleApiResponse'
        __BeagleWidget = 'apiResponse'
        Url = $Uri
        StatusCode = $response.StatusCode
        StatusDescription = $response.StatusDescription
        ResponseTime = $duration
        IsHealthy = ($response.StatusCode -eq $ExpectStatus)
        Body = $bodyPreview
        Method = 'GET'
        Duration = $duration
        ContentType = $response.ContentType
        ContentLength = $response.ContentLength
        Headers = $response.Headers
        Timing = $response.Timing
        Request = $response.Request
        RawBody = $response.RawBody
    }
}

Update-TypeData -TypeName 'BeagleApiSession' -DefaultDisplayPropertySet 'Name', 'BaseUrl', 'Auth', 'HeaderCount' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleApiResponse' -DefaultDisplayPropertySet 'StatusCode', 'Method', 'Url', 'ContentType', 'Duration' -Force -ErrorAction SilentlyContinue
Update-TypeData -TypeName 'BeagleApiHistory' -DefaultDisplayPropertySet 'Id', 'Timestamp', 'Method', 'Url', 'StatusCode', 'Duration' -Force -ErrorAction SilentlyContinue
