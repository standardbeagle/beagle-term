# PTY Mode Toggle Implementation Plan

## Overview

Add raw terminal mode (xterm.js + PTY) alongside the existing rich structured mode, allowing users to run full-screen TUI applications (htop, vim, claude, lazygit, etc.) while preserving PowerShell object pipeline features.

## User Experience

### Manual Toggle
- `/x` - Enter raw PTY mode with default shell (pwsh)
- `/x htop` - Enter raw PTY mode and run htop
- `/x vim file.txt` - Enter raw PTY mode and run vim

### Auto-Detection (Phase 2)
- Detect known TUI commands: htop, vim, nano, lazygit, k9s, claude, etc.
- Detect alternate screen buffer activation (`\x1b[?1049h`)
- Prompt user: "Run in terminal mode?" or auto-switch based on settings

### UI Behavior
```
┌─────────────────────────────────────────────────────────────┐
│ Rich Mode (normal)                                          │
│ ┌─────────────────────────────────────────────────────────┐ │
│ │ PS> Get-Process | Select -First 5                       │ │
│ │ ┌──────────────────────────────────────────────────┐    │ │
│ │ │ Name          │ Id    │ CPU    │ Memory         │    │ │
│ │ ├──────────────────────────────────────────────────┤    │ │
│ │ │ chrome        │ 1234  │ 45.2   │ 512 MB         │    │ │
│ │ └──────────────────────────────────────────────────┘    │ │
│ │ PS> /x htop                                             │ │
│ └─────────────────────────────────────────────────────────┘ │
└─────────────────────────────────────────────────────────────┘
                              ↓
┌─────────────────────────────────────────────────────────────┐
│ PTY Mode (xterm.js takes over)                              │
│ ┌─────────────────────────────────────────────────────────┐ │
│ │  htop - 2.3.0                                           │ │
│ │  CPU[||||||||||||     45.2%]  Mem[|||||||    2.1G/16G]  │ │
│ │  ─────────────────────────────────────────────────────  │ │
│ │  PID   USER     CPU%  MEM%  TIME+    COMMAND            │ │
│ │  1234  beagle   12.3  3.2   1:23.45  chrome             │ │
│ │  ...                                                    │ │
│ └─────────────────────────────────────────────────────────┘ │
│ [Background (Ctrl+Z)] [Exit (q)]              PTY: htop     │
└─────────────────────────────────────────────────────────────┘
```

### Backgrounding PTY Sessions
- Click "Background" button or Ctrl+Z (if app doesn't capture it)
- PTY session moves to sidebar (like current background processes)
- Rich terminal returns to foreground
- Click sidebar item to bring PTY back to foreground
- Multiple PTY sessions can exist simultaneously

## Architecture

### Component Structure
```
┌─────────────────────────────────────────────────────────────────┐
│                         App.svelte                              │
│  ┌────────────────────────────────────────────┐  ┌───────────┐  │
│  │           Main Content Area                │  │  Sidebar  │  │
│  │  ┌──────────────────────────────────────┐  │  │           │  │
│  │  │  RichTerminal (when no active PTY)   │  │  │  - BG     │  │
│  │  │  - Current Terminal.svelte           │  │  │    Procs  │  │
│  │  │  - Input enabled                     │  │  │  - Jobs   │  │
│  │  └──────────────────────────────────────┘  │  │  - PTY    │  │
│  │                   OR                       │  │    Sessions│  │
│  │  ┌──────────────────────────────────────┐  │  │           │  │
│  │  │  PtyTerminal (when PTY active)       │  │  │           │  │
│  │  │  - xterm.js                          │  │  │           │  │
│  │  │  - Full keyboard capture             │  │  │           │  │
│  │  └──────────────────────────────────────┘  │  │           │  │
│  └────────────────────────────────────────────┘  └───────────┘  │
└─────────────────────────────────────────────────────────────────┘
```

### Backend Components

```
src/BeagleTerm/
├── PowerShell/
│   ├── PowerShellHost.cs        (existing - rich mode)
│   ├── SessionManager.cs        (existing)
│   ├── BeagleJobManager.cs      (existing)
│   └── BackgroundProcessManager.cs (existing)
├── Pty/
│   ├── PtySession.cs            (new - wraps Pty.Net)
│   ├── PtySessionManager.cs     (new - manages multiple PTY sessions)
│   └── PtyOptions.cs            (new - configuration)
└── App/
    └── MessageRouter.cs         (extended with PTY messages)
```

### Message Protocol

#### PTY Creation
```typescript
// Request
{ type: "pty:create", payload: {
    command?: string,      // e.g., "htop" - defaults to pwsh
    args?: string[],       // command arguments
    cwd?: string,          // working directory
    cols: number,          // terminal columns
    rows: number           // terminal rows
}}

// Response
{ type: "pty:created", payload: {
    sessionId: string,
    pid: number,
    command: string
}}
```

#### PTY I/O
```typescript
// Input (keyboard → PTY)
{ type: "pty:input", payload: {
    sessionId: string,
    data: string           // raw input (could be base64 for binary)
}}

// Output (PTY → xterm.js)
{ type: "pty:output", payload: {
    sessionId: string,
    data: string           // raw output with VT sequences
}}
```

#### PTY Control
```typescript
// Resize
{ type: "pty:resize", payload: {
    sessionId: string,
    cols: number,
    rows: number
}}

// Background
{ type: "pty:background", payload: {
    sessionId: string
}}

// Foreground
{ type: "pty:foreground", payload: {
    sessionId: string
}}

// Close
{ type: "pty:close", payload: {
    sessionId: string
}}

// Exit notification
{ type: "pty:exited", payload: {
    sessionId: string,
    exitCode: number
}}
```


## Implementation Phases

### Phase 1: Core PTY Infrastructure
**Backend:**
1. Add `Pty.Net` NuGet package
2. Create `PtySession.cs` - wraps Pty.Net terminal
3. Create `PtySessionManager.cs` - manages sessions
4. Extend `MessageRouter.cs` with PTY message handlers
5. Wire up PTY output streaming

**Frontend:**
1. Add `xterm.js` and `xterm-addon-fit` packages
2. Create `PtyTerminal.svelte` component
3. Add PTY-related types to `types/index.ts`
4. Add PTY message handlers to stores

### Phase 2: UI Integration
1. Add `/x` command parsing in Terminal input
2. Create `activePtySession` state in App.svelte
3. Implement view switching (rich ↔ PTY)
4. Add PTY status bar indicator
5. Handle keyboard capture/release

### Phase 3: Session Management
1. Add PTY sessions to BackgroundSidebar
2. Implement background/foreground toggling
3. Handle multiple concurrent PTY sessions
4. Add session naming and identification

### Phase 4: Auto-Detection (Optional)
1. Create TUI command list (configurable)
2. Add alternate screen detection in output stream
3. Implement auto-switch prompting
4. Add user preferences for auto-detection

## Technical Details

### PtySession.cs
```csharp
public sealed class PtySession : IDisposable
{
    private IPtyConnection _pty;
    private readonly CancellationTokenSource _cts = new();

    public string Id { get; } = Guid.NewGuid().ToString();
    public string Command { get; }
    public int Pid => _pty.Pid;
    public bool IsRunning => !_pty.ExitCode.HasValue;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    public async Task StartAsync(PtyOptions options)
    {
        _pty = await PtyProvider.SpawnAsync(new Pty.Net.PtyOptions
        {
            App = options.Command ?? GetDefaultShell(),
            CommandLine = options.Args ?? Array.Empty<string>(),
            Cwd = options.Cwd ?? Directory.GetCurrentDirectory(),
            Cols = options.Cols,
            Rows = options.Rows,
            Name = "BeagleTerm"
        }, _cts.Token);

        _pty.ProcessExited += (s, e) => Exited?.Invoke(_pty.ExitCode ?? -1);

        // Start reading output
        _ = ReadOutputAsync();
    }

    private async Task ReadOutputAsync()
    {
        var buffer = new byte[4096];
        try
        {
            while (await _pty.ReaderStream.ReadAsync(buffer, _cts.Token) is int count && count > 0)
            {
                var output = Encoding.UTF8.GetString(buffer, 0, count);
                OutputReceived?.Invoke(output);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Write(string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        _pty.WriterStream.Write(bytes);
    }

    public void Resize(int cols, int rows)
    {
        _pty.Resize(cols, rows);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _pty?.Dispose();
    }

    private static string GetDefaultShell()
    {
        if (OperatingSystem.IsWindows())
            return "pwsh.exe";
        return Environment.GetEnvironmentVariable("SHELL") ?? "/bin/bash";
    }
}
```

### PtyTerminal.svelte (key parts)
```svelte
<script lang="ts">
  import { onMount, onDestroy } from 'svelte';
  import { Terminal } from '@xterm/xterm';
  import { FitAddon } from '@xterm/addon-fit';
  import { send, on } from '$lib/stores/messages';

  export let sessionId: string;

  let terminalEl: HTMLDivElement;
  let terminal: Terminal;
  let fitAddon: FitAddon;

  onMount(() => {
    terminal = new Terminal({
      cursorBlink: true,
      fontSize: 14,
      fontFamily: 'Cascadia Code, Consolas, monospace',
      theme: { background: '#1e1e1e' }
    });

    fitAddon = new FitAddon();
    terminal.loadAddon(fitAddon);
    terminal.open(terminalEl);
    fitAddon.fit();

    // Send input to backend
    terminal.onData((data) => {
      send('pty:input', { sessionId, data });
    });

    // Receive output from backend
    const unsubOutput = on('pty:output', (payload) => {
      if (payload.sessionId === sessionId) {
        terminal.write(payload.data);
      }
    });

    // Handle resize
    const resizeObserver = new ResizeObserver(() => {
      fitAddon.fit();
      send('pty:resize', {
        sessionId,
        cols: terminal.cols,
        rows: terminal.rows
      });
    });
    resizeObserver.observe(terminalEl);

    // Initial size
    send('pty:resize', { sessionId, cols: terminal.cols, rows: terminal.rows });

    return () => {
      unsubOutput();
      resizeObserver.disconnect();
      terminal.dispose();
    };
  });
</script>

<div class="pty-terminal" bind:this={terminalEl}></div>

<style>
  .pty-terminal {
    width: 100%;
    height: 100%;
  }
</style>
```

## File Changes Summary

### New Files
- `src/BeagleTerm/Pty/PtySession.cs`
- `src/BeagleTerm/Pty/PtySessionManager.cs`
- `src/BeagleTerm/Pty/PtyOptions.cs`
- `src/BeagleTerm.Frontend/src/lib/components/PtyTerminal.svelte`
- `src/BeagleTerm.Frontend/src/lib/stores/pty.svelte.ts`

### Modified Files
- `src/BeagleTerm/BeagleTerm.csproj` (add Pty.Net package)
- `src/BeagleTerm/App/MessageRouter.cs` (add PTY handlers)
- `src/BeagleTerm.Frontend/package.json` (add xterm packages)
- `src/BeagleTerm.Frontend/src/App.svelte` (view switching)
- `src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte` (/x command)
- `src/BeagleTerm.Frontend/src/lib/components/BackgroundSidebar.svelte` (PTY sessions)
- `src/BeagleTerm.Frontend/src/lib/types/index.ts` (PTY types)

## Dependencies

### Backend
```xml
<PackageReference Include="Pty.Net" Version="0.5.95" />
```

### Frontend
```json
{
  "@xterm/xterm": "^5.3.0",
  "@xterm/addon-fit": "^0.8.0",
  "@xterm/addon-web-links": "^0.9.0"
}
```

## Open Questions

1. **Binary WebSocket**: Should PTY I/O use binary WebSocket frames for efficiency, or stick with text (base64)?
2. **Shell selection**: Should `/x` default to pwsh or system shell? Configurable?
3. **Keyboard shortcuts**: Which shortcuts should BeagleTerm capture vs pass to PTY? (Ctrl+Shift+C for copy?)
4. **Session persistence**: Should PTY sessions survive app restart? (Probably not initially)
5. **Scrollback**: How much xterm.js scrollback? Configurable?
