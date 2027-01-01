---
paths:
  - "src/BeagleTerm.SessionServer/Pty*.cs"
  - "src/BeagleTerm.SessionServer/Managed*.cs"
  - "src/BeagleTerm.SessionServer/CellPixelSize.cs"
  - "src/BeagleTerm.SessionServer/NativeSignals.cs"
  - "src/BeagleTerm.SessionServer/FeedConnection.cs"
  - "src/BeagleTerm.SessionServer/TerminalInputWriter.cs"
  - "third_party/XTerm.NET/**"
  - "src/BeagleTerm.Frontend/src/lib/components/InlinePtyTerminal.svelte"
  - "src/BeagleTerm.Frontend/src/lib/stores/pty-reattach.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/readonly-terminals.svelte.ts"
  - "src/BeagleTerm.Core/Utilities/LaunchDirectory.cs"
---

# Terminals and screens

**Server-side terminal emulator.** Both PTY id-spaces — `ManagedSession` (`session.*`) and
`ManagedProcess` (`process.*`) — hold a `PtyScreen` fed from the same chunks as their output ring,
under the same `_bufferLock`. Attach and foreground both paint the **current screen**
(`TerminalSerializer`) rather than replaying the ring, then clear it so the client is not shown the
same output twice. The ring is the live-delivery path and the fallback if a snapshot cannot be
produced. One contract, one mechanism: the two id-spaces answered this differently for a while and
only one of them showed a full-screen program correctly. The exception is a **pipes** process
(`process.spawn` with `usePty: false` — `/claude`): a pipe has no screen, so nothing feeds the
emulator, attach never snapshots, and the ring inverts from fallback to mechanism — retained on
delivery (watermark, not removal) and replayed from the top to a new client, because its bytes ARE
the line protocol.

The transcript could only answer "what bytes went past", which is the wrong question: replay cost
grows with history, it can begin mid-escape-sequence once the ring evicts its head, and a
full-screen program's history is thousands of redraws of which only the last matters. Measured:
50 redraw frames reattach in **81 bytes**; 2000 lines of scrolling output in **31 KB**.

Consequences to know: a reattach no longer emits a `[beagleterm: N bytes dropped]` marker (the
screen has no gap to describe), and scrollback is bounded by `BEAGLE_SCREEN_SCROLLBACK` (500
lines) rather than by the ring's byte budget. The emulator is vendored at `third_party/XTerm.NET`
— see its README for provenance and re-sync, and **`EMULATOR-GAPS.md` in the fork for what it does
not implement**. Most gaps fail silently, so read that before debugging a rendering problem.

**A read-only terminal is a process with a screen and no child** (`bctl term create --readonly
--from-stdin`, docs/features/readonly-terminals.md). It is a `ManagedProcess` over a `FeedConnection`
instead of a PTY, so the fed bytes take the pump's path — ring, screen, redaction, attach painting,
`term read`/`watch` — and nothing in that path knows the difference. What differs is decided in three
places only: `TerminalInputWriter` refuses every input (`read-only`) before any policy, `process.feed`
accepts bytes only from the creating connection or the terminal its token proves, and the feed's end
keeps the terminal live with its final screen (idle, "feed ended") unless it was created to close. Never
give it a pid (`Pid` is 0/null, and every signalling path skips that), and never let a feed buffer grow:
a chunk waits while `FeedConnection.PauseBytes` are unread. After a restart the only thing that says a
tile WAS read-only is the daemon-reserved tag `beagle:readonly` on its desktop row (no client may set or
remove it); restore reads it and offers no Restart, because the recorded command is the terminal's title
and running it is exactly the wrong thing. The window's marker and key hint read the daemon's live
`readonly`/`ended` (`readonly-terminals.svelte.ts`) and send nothing from the terminal.

**Inline images survive a reattach while they are on screen.** A sixel (`DCS q`) or iTerm2 image
(`OSC 1337;File=…;inline=1`) moves the window's cursor (@xterm/addon-image) by its height in rows,
so a screen that ignored it painted everything after the image that many rows too high on
reattach, and never the image. The window now sends its cell size in CSS pixels (`cellWidth` /
`cellHeight`, unrounded — the addon divides by exactly this) on `process:spawn` / `attach` /
`resize`; the daemon (`CellPixelSize`) gives it to the PTY as its pixel size on Unix and to the
screen, which sizes the image without decoding it, advances the cursor exactly as the addon does,
records tiles on the cells, and re-emits the raw sequence in a snapshot (`XTerm.Images`). No cell
size → an image moves nothing, as before. Bounds, and what is not restored (scrolled-off,
reflowed, other cell size), are in `EMULATOR-GAPS.md`. The addon refuses an iTerm2 image without its exact
`size`, and a TIFF; the window puts both right first (`iterm-image.ts`: chafa, ranger). `InlineImageDecoder`
decides by the same rule: change both, or the text after a picture moves on reattach. A program looks up its
pixel size once, at once (timg), so on Linux it is set before the program runs (`PtyWinsize.SpawnAsync`, while
Porta.Pty holds the child), also in the PTY host.

**Nested alternate screens come back intact.** xterm has one alternate screen, so a full-screen
program started from another (vim from less, an agent opening `$EDITOR`, a pager inside a TUI)
returned to the MAIN screen on exit and the outer program's frame was gone until it redrew — and one
that drew once never did. The daemon's emulator stacks them, a deliberate divergence from xterm
(`third_party/XTerm.NET/Terminal.AltScreenStack.cs`, `EMULATOR-GAPS.md` "Deliberate divergences"):
a DIFFERENT, live program entering the alternate screen while in it saves the active one (cells,
cursor, DECSC, kitty flags, modes, images) and starts a fresh one; the owner's exit brings it back;
leaving with nothing saved is the single alternate screen exactly as before. "Who" is
`PtyScreenOwners` (Linux: `tcgetpgrp` on the master, then the youngest live process of that group in
`/proc`, by pid + start time — less runs vim through `system()`, so the group alone cannot tell them
apart), asked only at alternate-screen switches. The same program entering again (`tput smcup`
twice, `initscr` again, a redraw re-asserting the mode) is NOT nesting and gets xterm's one screen:
a naive stack left it a stale layer between its exit and the shell. No source (ConPTY on Windows,
macOS) means no stacking at all. A saved layer whose owner exited is dropped; a blank screen is not
saved; at most 8 layers / 1M cells, oldest dropped with a daemon log line; RIS clears the stack. The window's xterm.js cannot
stack and drops to its main screen on the inner exit, so the restore is a TRIGGER on the repair
path below, not a path of its own: `PtyScreen.AltScreenRestores` moving across a feed marks a
repaint owed (`PtyOutputPump._repaintOwedThroughSeq`), and the holder is sent RIS + the restored
screen in place of the chunks through it — the exit itself never reaches the window. A detached
PTY needs nothing: the attach paints the restored screen and settles the debt. Every snapshot now
paints the normal screen (with scrollback) under the alternate one
(`IncludeNormalUnderAlternate`), or the window would have an empty main screen to return to when the
outer program exits — which an attach in the middle of vim already did.

**A repaint says the size it is drawn for, and the window draws it at that size.** The snapshot ends by placing the cursor on a
row of the daemon's screen, and a pane that has just opened is still moving, so the window's terminal can have other rows by the time
the repaint comes: the cursor landed too high, and what the program printed next went over the last lines for good, with no gap to see.
Every repaint (attach, gap, alternate screen, ended program) therefore starts with RIS and `OSC 7748 ; COLS ; ROWS`
(`PtyOutputPump.RepaintSize`); `repaint-size.ts` gives the terminal that size for the one write and then its own back. Any new
sender or reader of a repaint keeps both halves (`PtyOutputResyncPaintTests`, `terminal-hidden-output.spec.ts`).

**A terminal that missed bytes is repainted from the daemon's screen, never left to the next redraw.**
Most TUIs redraw constantly, so a block that lost the start of its stream healed a moment later and
the loss went unseen; a program that draws ONCE and waits — Antigravity's `agy` sign-in menu, a
picker, a pager on a short file — never draws again, and its block sat at "Waiting for agy to draw…"
for good while the daemon's own screen held the menu. Every way the stream reaching a block can
diverge from the process now ends in the same remedy, because the daemon has the screen and the cure
must not depend on having seen byte zero: `InlinePtyTerminal.resyncFromScreen` resets the xterm
through its write queue and has the holder attach again (`processStore.resyncProcess` — the
foreground is left alone), which the daemon answers with the current screen and a fresh flow-control
window. Its triggers: a reconnect (`pty-reattach.ts`), a pre-subscription buffer that lost bytes
(`onOutput`'s `onGap` — the byte cap or the process cap evicted some), and a block bound for
`RESYNC_UNPAINTED_MS` (2.5s, once per bind) with nothing drawn. The daemon does the same on its own
side: a held screen process whose ring overflowed is sent RIS + its screen
(`PtyOutputPump.TryRepaintFrameLocked`) instead of the `[beagleterm: N bytes … dropped]` marker, which
spliced text into a full-screen UI; a pipe still gets neither. `pty-draw-once.spec.ts` is the
regression: a fake that sends agy's terminal queries, draws one alternate-screen menu and then only
re-asserts modes. A new way to lose output gets a trigger here, never its own repair.
The attach paint itself starts with RIS too (`PtyOutputPump.ResumeAsync`, the same frame): output
the pump delivered before a resync's claim is still in flight when the window resets, lands on the
cleared terminal, and a paint without its own reset was then drawn after it — a restarted shell's
prompt twice on one line (`PtyOutputResyncPaintTests`).

**The daemon's working directory is `/` (the system drive's root on Windows), set at launch.** Developer
tools claim processes by working directory: agnt's duplicate scanner, started from `~`, grouped same-named
commands (`dotnet`) under `~` and SIGTERMed all but the lowest pid, and a remote daemon launched from the
SSH/WSL shell's `~` was one of them, taking every terminal with it. `LaunchDirectory.ForDaemon` is the one
rule; `LocalSessionBridge`, the live-upgrade successor and the runspace hosts name it in their start info,
`DaemonStartScript` launches between `cd /` and a `cd` back, the `--attach`/`--tcp-relay` relays start with
`cd /;` (`RemoteHostLayout.FromNeutralDirectory`), and the daemon modes enter it themselves as a backstop.
Nothing for the user runs there: a terminal starts at home or the folder it was asked for, and no fallback in
the daemon may name `Environment.CurrentDirectory` (`LaunchDirectoryTests` fails on one).

**Signal dispositions are inherited, and `SIG_IGN` survives `exec`.** The daemon is started as a
background job over SSH/WSL, and a shell sets `SIGINT`/`SIGQUIT` to `SIG_IGN` for background
jobs. An ignored disposition passes through `exec` — a *handler* does not, it is reset to the
default — so it reached every PTY child and every child of those. Ctrl+C did nothing in any
remote terminal for as long as that was true. `NativeSignals.ClearInheritedSignalIgnores` writes
`SIG_DFL` over it at daemon startup, BEFORE .NET's `PosixSignalRegistration`: .NET then installs
a real handler so graceful shutdown still works, and a handler is what the children want to
inherit. Reversing that order silently restores the bug. `SIGPIPE` is left ignored; the runtime
depends on it.

This is worth knowing because every local signal looked correct while it was broken: termios
showed `isig`, `echoctl`, `intr = ^C`; the shell had a controlling terminal and its children were
in the foreground process group; and the `^C` byte reached the line discipline — it was echoed.
Interactive bash re-enables `SIGINT` for ITSELF, so the interrupt worked at an idle prompt and
only failed against a foreground child, which reads like a delivery bug and is not one. The
fastest confirmation is `grep SigIgn /proc/<daemon-pid>/status` — bit 2 set means every terminal
under that daemon has a dead Ctrl+C.
