---
paths:
  - "src/BeagleTerm/Program.cs"
  - "src/BeagleTerm/App/HiddenConsole.cs"
  - "src/BeagleTerm/App/PhotinoLogging.cs"
  - "src/BeagleTerm/App/UiResponsivenessProbe.cs"
  - "src/BeagleTerm/App/DiagnosticLog.cs"
---

# The GUI process

- **The GUI takes a hidden console at startup on purpose** (`HiddenConsole.ClaimHidden`, first
  statement in `Main`). Creating a local PTY allocates a classic console host in-process — a
  `conhost.exe 0x4` appears alongside the pseudoconsole's own
  `conhost.exe --headless --width .. --height ..`. The daemon does this too and never flashes,
  because `LocalSessionBridge` starts it with `CreateNoWindow = true` and a console allocated
  under that flag is born hidden; an Explorer-launched GUI has no such flag, so the same
  allocation produced a visible `ConsoleWindowClass` window (measured 895x518, visible 38ms,
  ~17s in). Claiming it first makes the later allocation a no-op. `AllocConsole` **replaces the
  process's std handles**, so the original ones are saved and restored — without that, a
  supervisor capturing the dev backend's stdout loses it and a healthy process looks dead.
  If a console already exists (terminal launch, `dotnet run`) it is left alone: it is the user's.
  A ZERO original handle (every Explorer launch) is restored as zero too, so `Console.Out` is a
  null stream: nothing in the GUI may write to the hidden console. It used to be left as stdout,
  Photino logged every web message to it from the UI thread, and that hidden conhost burned 3x
  the daemon's CPU while each write could stall the window ("Not Responding") under memory
  pressure. Photino's own logging is off for the same reason (`BEAGLE_PHOTINO_LOG_VERBOSITY`
  turns it back on for debugging; `PhotinoLogging`).

- **The GUI's debug log is per instance.** `debug-<stamp>-<pid>.log` lives in `%APPDATA%\BeagleTerm`
  for the installed app (`default`) and in `%APPDATA%\BeagleTerm\instances\<name>` for a named one —
  `instances\dev` for the dev backend, `instances\e2e` for E2E (tman's own backend log stays 0 bytes).
  Test hosts never write either: the test assembly points `BEAGLE_DEBUG_LOG_DIR` (and the daemon's
  `BEAGLE_SERVER_LOG`) into a directory of each host's own under its run temp root (`TestTemp`) from a
  module initializer, so hosts running side by side never prune or share each other's logs. The daemon's log is separate
  (`~/.beagle-term/server[-<instance>].log` on the host that runs it).
  Grep it for `[UiProbe]` before guessing at a "Not Responding" report or a memory complaint
  (`UiResponsivenessProbe`): a stalled UI thread is logged while it lasts and again with its length,
  with the outbound backlog and memory at that moment, and a `memory:` line every 15 minutes splits
  private bytes into GC heap per generation, committed-but-free GC memory, and the native rest.
