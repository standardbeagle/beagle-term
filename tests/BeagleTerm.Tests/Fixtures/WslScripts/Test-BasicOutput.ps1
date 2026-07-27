# Test-BasicOutput.ps1
# Verifies text output capture across PowerShell output streams.
# Expected: deterministic output lines from Write-Output, Write-Host,
#           Write-Warning, Write-Verbose, and Write-Information.

Write-Output 'OUTPUT:hello-basic'
Write-Output 'OUTPUT:second-line'
Write-Host 'HOST:from-write-host'
Write-Warning 'WARN:expected-warning'
Write-Verbose 'VERBOSE:verbose-detail' -Verbose
Write-Information 'INFO:informational-msg'

# Multi-word output to verify no truncation
Write-Output 'OUTPUT:the quick brown fox jumps over the lazy dog'

# Numeric output to verify type handling
Write-Output 42
Write-Output 3.14
