$ErrorActionPreference = 'Stop'

# Close the inherited Windows handle itself. Node/libuv retains another stdout
# handle on Windows even after fd 1 and its exposed pipe handle have been closed.
#
# Nothing here may run before the handshake. This used to Add-Type the P/Invoke
# shim at the top of the script, and that is a Roslyn compile: on a loaded test
# host it took 16s+ before `initialize` was answered, and the lifecycle test's
# 15s create budget failed on a mock that was merely still compiling. So the
# handle is closed only when `test/close-output` asks for it, through the
# runtime's own GetStdHandle and a SafeFileHandle (CloseHandle on dispose) -
# no compiler at all. The compiled shim remains as the fallback should the
# runtime's internal interop type ever move.
function Close-AgentStdout {
    $kernel32 = [Console].Assembly.GetType('Interop+Kernel32')
    $getStdHandle = if ($kernel32) {
        $kernel32.GetMethod('GetStdHandle', [Reflection.BindingFlags]'NonPublic,Public,Static')
    }
    if ($getStdHandle) {
        $handle = [IntPtr]$getStdHandle.Invoke($null, @([int]-11))
        [Microsoft.Win32.SafeHandles.SafeFileHandle]::new($handle, $true).Dispose()
        return
    }

    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class AgentStdout
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    public static void Close()
    {
        if (!CloseHandle(GetStdHandle(-11)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@
    [AgentStdout]::Close()
}

$inputReader = [IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::UTF8, $true)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
while ($null -ne ($line = $inputReader.ReadLine())) {
    $request = ConvertFrom-Json -InputObject $line
    if ($request.method -eq 'test/close-output') {
        [Console]::Out.Flush()
        Close-AgentStdout
        continue
    }
    $result = if ($request.method -eq 'initialize') {
        @{ protocolVersion = 1 }
    } else {
        @{ sessionId = 'eof-agent' }
    }
    [Console]::WriteLine((ConvertTo-Json -Compress -Depth 5 -InputObject @{
        jsonrpc = '2.0'; id = $request.id; result = $result
    }))
    [Console]::Out.Flush()
}
