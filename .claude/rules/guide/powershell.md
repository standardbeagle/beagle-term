---
paths:
  - "src/BeagleTerm.Core/PowerShell/**"
  - "src/BeagleTerm.SessionServer/RunspaceHost/**"
  - "src/BeagleTerm.SessionServer/PowerShellWarmup.cs"
  - "src/BeagleTerm.SessionServer/SpareHostPool.cs"
  - "src/BeagleTerm.SessionServer/SessionManagerInstance*.cs"
  - "src/BeagleTerm.SessionServer/ConsolePromptBroker.cs"
  - "src/BeagleTerm.Frontend/src/lib/components/ConsolePrompt.svelte"
---

# PowerShell

**Session construction is the daemon's slowest operation, and it is warmed, not fast.**
Almost all of it is one-time-per-process, not per-runspace. Measured cold (Windows, Debug):
~6.5s for the first `PowerShellHost` (`psbashModule=4263ms`, `inject=1050`, `setLocation=610`,
`iss=603`), ~1.7s for one built after another has completed. So `Program.WarmPowerShellInBackground`
builds a **complete throwaway host** at daemon boot, and `PowerShellWarmup` serializes host
construction so the prewarm and an early `sm.connect` cooperate instead of racing — building
concurrently costs ~4.8s and captures almost none of the benefit. Cold `sm.connect` measured
9-11s before, ~2s after. The earlier prewarm opened a bare runspace, which warmed `runspaceOpen`
(32ms of 6500) and nothing else; it measured as no improvement because it was none.
`PowerShellHost.StageLogger` prints the per-stage breakdown to the daemon log — use it rather than
guessing, since an in-test measurement of the same code reports a fraction of the real cost.

The prewarm then warms completion (`PowerShellHost.WarmCompletions`, outside the gate, Lowest
priority): the first command-name Tab in a process analyses every module on the path and overran
the engine's 2s budget (3.4s, no native completions); after it a session's first `Get-Proc` is
~65-125ms. Never "fix" that by raising `CompletionTimeoutMs` — it bounds how long Tab holds the
runspace ahead of the next command. Every connect after the first adopts a **spare host**
(`SpareHostPool`, one at most, real daemon only): built after a connect got its host and only
when no other connect is getting one (a restore burst builds exactly as before), handed out only
to an identical `SpareHostSpec` (PATH env + `defaultPsBashRc`) and an unchanged `~/.psbashrc`
fingerprint, otherwise discarded. A connect that finds it still building waits for it rather than
building fresh — it holds the gate, so a fresh build would wait for it anyway. Measured second
`sm.connect`: 1.0-1.7s → 4-9ms (`SpareHostProbe`). `BEAGLE_SPARE_HOST=off` switches it off.

**The runspace runs one pipeline, and every read is a pipeline.** Completions, `Get-ChildItem` for
the file tree, `Env:`, `Set-Location`, the `Get-Command` behind PTY routing — each is a pipeline
on the session's one runspace, and only `ExecuteAsync` took the exec gate. The dispatcher's
per-session ordering does not cover this: `sm.exec` is answered before its pipeline finishes, so
anything keyed to that session runs concurrently with it. Whenever a command was running, a read
threw *"Pipelines cannot be executed concurrently on the same runspace"* — into the running
command, into the file tree, into the next command's routing, and at startup into whatever restore
asked for first while a restored command was still running. `SessionManagerInstance.WithRunspace`
now takes the gate for every read: a short wait (2s), then `RunspaceBusyException`, which handlers
answer as *"The session is busy running a command"* rather than the runspace's own error. Two
cases are different on purpose: a client-supplied `cwd` is applied INSIDE the command's own turn
(`ExecuteAsync(syncCwd:)`), never by the caller before queueing; and `ResolveCommandForPty` WAITS
for the running command (30s) rather than reporting busy, because the caller is about to queue the
next command anyway and "busy" would leave it unroutable. The PS version is read once at
construction; `GetEnvironmentInfo` never touches the runspace again (`sm.connect`'s reattach reply
asked for it against a busy runspace on every reload that landed mid-command). The working directory is read after
every command however it ended, without a pipeline on a local runspace; a read that fails is logged and
read again before the next answer (`_cwdUnread`), never taken for "it did not move". `ps.cancel` names
its execution: an unnamed one that arrived late ended the NEXT command with a bare -1. Pinned by
`RunspaceBusyTests` (Integration category, `tman test`).

**A command that asks is answered in its block, by the window that ran it, and by nobody else.** The
session runspace runs under `BeagleHost` (`PowerShell/Prompts`), not PowerShell's `DefaultHost`, whose
null UI made `Read-Host`, `Get-Credential`, `-Confirm`, `PromptForChoice` and a missing mandatory
parameter fail with "the host program or the command type does not support user interaction". Each
command's turn installs its answerer (`PowerShellHost.ExecuteAsync(prompts:)`, under the turn's own
token, removed when the turn ends), so a prompt happens inside the command's turn on the exec gate
and a later pipeline (a completion, a read) can never be answered by it. The daemon's
`ConsolePromptBroker` is that answerer for an `sm.exec` that said `prompts: true` (the GUI always
does): `sm.promptOpened` → the block draws it (`ConsolePrompt.svelte`) → `sm.promptAnswer`, which is
UNORDERED (the command holds its manager's chain while it waits — ordered, the answer would wait for
itself) and accepted only from the manager's owner. Esc/Ctrl+C and silence for the person's budget
(`BEAGLE_CONSOLE_PROMPT_TIMEOUT`, 10 min) stop the command through the cancel path with a reason
(`SmExecutionRecord.CancelReason`). Everything else — `ps.execute` (MCP `powershell_exec`,
`bctl exec`), an older GUI, a runspace host — has no answerer and fails AT ONCE with
`BeagleHostUserInterface.NoAnswererMessage`: never leave an automated caller waiting on a question
nobody can see. A masked field's value exists only on its way to the host's `SecureString`: the
timeline, the transcript, `sm.promptClosed` and the page all say `[hidden input]`. A prompt left 15s
also becomes a host notice ("answer it on the desktop"), which is how a paired phone hears of it;
the phone cannot answer it. The host's `Write*` are no-ops (the streams carry output) and it has no
RawUI, exactly as before.

**A Windows script's `curl.exe` runs curl on Linux/macOS** (`NativeExeAliases`, a not-found lookup
action installed last): only for an allowlisted bare name that resolves to a native program —
`find.exe`/`sort.exe`/`timeout.exe` are different programs under the same bare name, and must stay
"not found". For curl, an exact `NUL` after `-o`/`--output` is `/dev/null`. PTY routing does the same
rewrite (`CommandAliasResolver.ExeAliasLine`).

**PowerShell.** `PSHOME` must be set to `AppContext.BaseDirectory` before any SDK call. No
`PublishSingleFile` (`PSSnapInReader` needs `Assembly.Location`).

**What the hosted SDK writes to syslog has one owner: `PowerShellLogging`** (`BeagleTerm.Core/PowerShell`), applied
right after PSHOME by every process that hosts PowerShell (GUI, daemon, `--ps-host`). PowerShell reads its logging
settings only from `powershell.config.json` in the directory System.Management.Automation.dll was loaded from —
the app directory in a published build, `runtimes/<os>/lib/<tfm>/` in a portable one (dev backend, test host), never
the machine pwsh's — and on Linux/macOS, with no setting, it logs every script block it judges suspicious (Add-Type,
Marshal, reflection) to syslog at Warning, the block's text included: the user's commands in the system journal, and
2.4 GB a day on a CI runner from the test host alone. The rule: **Windows** writes nothing (those settings are Unix-only,
and Group Policy's ScriptBlockLogging outranks the file anyway, so an admin's policy is honoured as it always was);
**Linux/macOS** copies `LogLevel` and `PowerShellPolicies.ScriptBlockLogging` from the system `powershell.config.json`
of an installed pwsh (the one on PATH, then `/opt/microsoft/powershell/*`, `/usr/local/microsoft/powershell/*`) when an
admin set either, and otherwise writes `LogLevel: Error`. Script-block logging is a security-audit channel: the rule
replaces PowerShell's default, never a choice someone made, so a file beside the app that sets logging without the
`BeagleTerm.Logging` marker is left alone. **The quiet file is shipped, not only written:** every package carries it
beside the SDK (`BeagleTerm.Core/PowerShell/PowerShellLogging.props`, imported by the GUI and the session server, so every
publish path and both remote payloads have it; `verify-package.ps1` fails one without it), with exactly the text the rule
decides, so a normal start writes nothing. The startup write is left for a machine whose admin configured logging, never
inside a signed macOS `.app` bundle (a file written there breaks the seal), and a read-only install keeps the shipped
file. The test project ships its own `powershell.config.json` (always Error).
Diagnose with `journalctl -t powershell`, and the `PowerShellLogging` line in the daemon or GUI log.

**A bash-mode command line is transpiled whenever it parses as bash, and the transpiler flattens
to text in front of anything it does not implement.** `ls /tmp | Select-Object -First 3` came back
from `BashTranspiler` as `Invoke-BashLs /tmp | ForEach-Object { Get-BashText $_ } | Select-Object
-First 3` — three plain lines — while `ls /tmp | Where-Object { $true }` (BeagleTerm
runs a pipe into a cmdlet with a script block as PowerShell, `PowerShellStage`, so it is not
transpiled) kept the rich table. `PowerShellHost.TranspileBashStatic`
is the one place a transpilation is accepted, and `KeepObjectsForObjectCmdlets` removes that
flattening in front of cmdlets that shape objects (`*-Object`, `Format-*`, `ConvertTo-*`,
`Export-*`, `Get-Member`, `Out-GridView`); text readers (`Select-String`, `Out-File`) keep it.
When an `ls`/`grep`/`ps` pipeline renders as text, print what the transpiler made of it before
looking anywhere else:
`[PsBash.Core.Transpiler.BashTranspiler]::Transpile('...')` after `Add-Type` on the two
`PsBash.*.dll` beside the backend.

A transpilation counts as bash when it runs a ps-bash builtin (`Invoke-Bash*`,
`[PsBash.Cmdlets.BashVariableStore]` / `BashShellState`, `Enter-BashNativeStdin`) or the line starts
with `NAME=value`. Word-expansion helpers alone (`Resolve-BashCommand`, `ConvertTo-BashGlob`) are
what a PowerShell line that parses as bash produces, and do not count; nor does a lone `cd`'s
`[PsBash.Cmdlets.BashRuntime]`, which must reach the session's own (smart) `cd`. Builtins the transpiler implements inline (`export`,
`readonly`, `declare`, `(exit N)`) name no `Invoke-Bash`, so they were refused and ran as text.
Routing has the matching rule: Get-Command finds no `export`, so a bash builtin
(`CommandAliasResolver.IsShellBuiltin`, ps-bash's own list) or an assignment-only line
(`IsAssignmentOnly`) runs in the session and is never handed to a terminal as a program.
