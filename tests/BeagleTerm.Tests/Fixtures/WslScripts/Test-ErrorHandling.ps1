# Test-ErrorHandling.ps1
# Verifies error capture and non-terminating vs terminating error behavior.
# ScriptRunner sets exit code 1 when any error callback fires.

# Non-terminating error -- execution continues after this
Write-Error 'ERROR:non-terminating-error'

# Output after non-terminating error proves execution continued
Write-Output 'OUTPUT:after-non-terminating'

# Try/catch around terminating error -- caught, so script continues
try {
    throw 'ERROR:caught-terminating'
}
catch {
    Write-Output "OUTPUT:caught-exception:$($_.Exception.Message)"
}

# Second non-terminating error to verify multiple errors are captured
Write-Error 'ERROR:second-error'
Write-Output 'OUTPUT:after-second-error'

# Final output proves script completed
Write-Output 'OUTPUT:script-completed'
