$ErrorActionPreference = 'Stop'

# Close the inherited Windows handle itself. Node/libuv retains another stdout
# handle on Windows even after fd 1 and its exposed pipe handle have been closed.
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

$inputReader = [IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::UTF8, $true)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
while ($null -ne ($line = $inputReader.ReadLine())) {
    $request = ConvertFrom-Json -InputObject $line
    if ($request.method -eq 'test/close-output') {
        [Console]::Out.Flush()
        [AgentStdout]::Close()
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
