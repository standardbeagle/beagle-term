# A stand-in for beagle-web on a computer with no desktop window (docs/design/web-client/DESIGN.md, "Pairing from
# another computer"), for remote-web-pairing.spec.ts. Run INSIDE the WSL distro the window is attached to, it does
# what the web host does there and nothing more:
#   - reaches the distro's session server for this instance the way the web host does (its socket, `auth` with the
#     owner-only key beside it), and declares itself a REMOTE window;
#   - registers its origin (webhost.register);
#   - answers the window's webhost.request for a pairing code with a fixed one, then asks the user about a device
#     (webdevice.ask), exactly as the web host does when a phone posts that code.
# It prints one line per step on stdout — "registered <id>", "code <code>", "asked", "outcome <allowed|denied|...>",
# then "scope <scope> <true|false>" for each scope the window sets on the allowed device — and runs until -Seconds
# pass or its connection closes (the spec kills it). Nothing here can answer the card: only the user's window can.
param(
    [string]$Instance = 'e2e',
    [Parameter(Mandatory)] [string]$Origin,
    [string]$Label = 'E2E phone',
    [string]$Fingerprint = 'E2EA-B2CD',
    [int]$Seconds = 170
)
$ErrorActionPreference = 'Stop'

function Say([string]$line) { [Console]::Out.WriteLine($line); [Console]::Out.Flush() }

# The instance's runtime directory, as SocketPathBuilder names it: $XDG_RUNTIME_DIR/beagle-term-<instance>, else a
# /tmp fallback. Search both rather than restate every fallback rule.
$keyFile = $null
$candidates = @()
if ($env:XDG_RUNTIME_DIR) { $candidates += Join-Path $env:XDG_RUNTIME_DIR "beagle-term-$Instance/session-server.sock.key" }
$candidates += "/run/user/$(id -u)/beagle-term-$Instance/session-server.sock.key"
$keyFile = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $keyFile) {
    $keyFile = Get-ChildItem -Path "/run/user/$(id -u)", '/tmp' -Filter 'session-server.sock.key' -Recurse -Depth 2 -ErrorAction SilentlyContinue |
        Where-Object { $_.DirectoryName -like "*beagle-term*$Instance*" } | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $keyFile) { Say "no-daemon"; exit 2 }
$socketPath = $keyFile.Substring(0, $keyFile.Length - '.key'.Length)

$socket = [System.Net.Sockets.Socket]::new([System.Net.Sockets.AddressFamily]::Unix, [System.Net.Sockets.SocketType]::Stream, [System.Net.Sockets.ProtocolType]::Unspecified)
$socket.Connect([System.Net.Sockets.UnixDomainSocketEndPoint]::new($socketPath))
$stream = [System.Net.Sockets.NetworkStream]::new($socket, $true)
$reader = [System.IO.StreamReader]::new($stream)
$writer = [System.IO.StreamWriter]::new($stream)
$writer.AutoFlush = $true
$script:nextId = 10
function Send([object]$id, [string]$method, [hashtable]$params) {
    $writer.WriteLine((@{ jsonrpc = '2.0'; id = $id; method = $method; params = $params } | ConvertTo-Json -Compress -Depth 8))
}

Send 1 'auth' @{ key = (Get-Content -Raw $keyFile).Trim() }
Send 2 'webhost.register' @{ window = $true; remote = $true; origin = $Origin }

$alphabet = '0123456789abcdefghjkmnpqrstvwxyz'
$code = -join (1..26 | ForEach-Object { $alphabet[(Get-Random -Maximum 32)] })
$asked = $false
# The one device this web host has paired, once the window allowed it (device.setScope changes its scopes).
$script:device = $null
$deadline = (Get-Date).AddSeconds($Seconds)
$read = $null
while ((Get-Date) -lt $deadline) {
    # One read until it has a line: a second one beside it is refused, and ended this script after 5 quiet seconds.
    if (-not $read) { $read = $reader.ReadLineAsync() }
    if (-not $read.Wait([TimeSpan]::FromSeconds(5))) { continue }
    $line = $read.Result
    $read = $null
    if ($null -eq $line) { Say 'closed'; exit 3 }
    $m = $line | ConvertFrom-Json
    if ($m.id -eq 1 -and $m.error) { Say 'auth-refused'; exit 2 }
    if ($m.id -eq 2) {
        if ($m.error) { Say "register-refused $($m.error.message)"; exit 2 }
        Say "registered $($m.result.id)"
    }
    elseif ($m.method -eq 'webhost.request') {
        $op = $m.params.op
        $result = switch ($op) {
            'code.create' { @{ code = $code; expiresAt = (Get-Date).ToUniversalTime().AddMinutes(5).ToString('o') } }
            'devices.list' { @{ devices = @($script:device) } }
            'device.setScope' {
                $scopes = @($script:device.scopes | Where-Object { $_ -ne $m.params.scope })
                if ($m.params.enabled) { $scopes += $m.params.scope }
                $script:device.scopes = $scopes
                Say "scope $($m.params.scope) $($m.params.enabled.ToString().ToLowerInvariant())"
                @{ devices = @($script:device) }
            }
            default { @{ error = 'bad-request' } }
        }
        $script:nextId++
        Send $script:nextId 'webhost.reply' @{ requestId = $m.params.requestId; result = $result }
        if ($op -eq 'code.create') {
            Say "code $code"
            if (-not $asked) {
                $asked = $true
                Send 3 'webdevice.ask' @{ window = $true; remote = $true; label = $Label; fingerprint = $Fingerprint }
                Say 'asked'
            }
        }
    }
    elseif ($m.id -eq 3) {
        Say "outcome $($m.result.outcome)"
        if ($m.result.outcome -eq 'allowed') {
            $now = (Get-Date).ToUniversalTime().ToString('o')
            $script:device = [ordered]@{ id = 'd_e2ephone'; label = $Label; fingerprint = $Fingerprint; scopes = @('observe', 'respond');
                createdAt = $now; lastSeenAt = $now; connected = 1 }
        }
        else { exit 0 }
    }
}
Say 'timeout'
exit 0
