# XTerm.NET (vendored)

Headless VT100/xterm terminal emulator. A .NET port of xterm.js's architecture — same
`EscapeSequenceParser` / `InputHandler` / `BufferLine` / `CircularList` shape — which is why the
daemon and the frontend's xterm.js agree on semantics by construction.

MIT licensed, © Tom Laird-McConnell. `LICENSE` in this directory is the upstream file, unmodified.

## Provenance

| | |
|---|---|
| Upstream | https://github.com/tomlm/XTerm.NET |
| Fork | https://github.com/andylbrummer/XTerm.NET |
| Branch | `feature/byte-feed-and-serializer` |
| Vendored at | `d1ce83c` |
| Upstream base | `5d1c08e` (v1.0.15) |

## Why vendored rather than a submodule or a package

A **submodule** would be checked out empty in CI: all three workflows use a plain
`actions/checkout@v4` with no `submodules:` key, and the failure mode is a missing directory
rather than a clear error. A **NuGet package** would add entries to `packages.lock.json`, which
carries the RID-churn hazard documented in AGENTS.md § Security requirements #5.

Vendoring the source costs a re-sync step and buys a build that works from a plain clone.

## What the fork adds

Five changes on top of upstream, each a separate commit so they can be sent upstream
independently:

- **`TerminalByteFeed`** — stateful UTF-8 decoding across chunk boundaries. `Terminal.Write` takes
  a string, but a PTY delivers bytes split at arbitrary offsets, and
  `Write(Encoding.UTF8.GetString(chunk))` corrupts every multi-byte sequence that straddles a read.
- **`TerminalSerializer`** — renders current state as replayable escape sequences. Screen-sized
  rather than history-sized, which is what attach needs.
- **`BufferCell.Hyperlink`** — OSC 8 was raised as an event and never stored, so links vanished
  from any redraw.
- **`Terminal.OscReceived`** — the raw payload of every OSC sequence, before built-in handling, so a
  host can act on notifications/progress/app state the emulator draws nothing for.
- **Reflow on resize** — width changes clipped long lines and left wrapped ones broken at the old
  margin.

`EMULATOR-GAPS.md` in the fork lists what is still *not* implemented and the symptom each
omission produces. Read it before debugging a rendering problem — most gaps fail silently.

## Re-syncing

```bash
# In the fork
cd ../XTerm.NET
git fetch upstream && git rebase upstream/main   # or merge
dotnet test src/XTerm.NET.Tests                  # 658 tests

# Copy the library source back here, preserving the vendored csproj and this README
cd ../beagle-term
cp -r ../XTerm.NET/src/XTerm.NET/* third_party/XTerm.NET/
git checkout third_party/XTerm.NET/XTerm.NET.csproj   # keep the vendored csproj
rm -rf third_party/XTerm.NET/bin third_party/XTerm.NET/obj
tman gate
```

Then update the **Vendored at** SHA above. If you skip that, the next person cannot tell what is
local and what is upstream, which is the whole failure mode vendoring invites.

## Local modifications

`XTerm.NET.csproj` is replaced (upstream's packs a NuGet package and references
`../../README.md` and `../../icon.png`, neither of which exists here) and additionally declares
`InternalsVisibleTo("BeagleTerm.Tests")`.

Beyond that, this directory **diverges from the fork commit named above** by the changes listed
here. They were made in this repository because no fork push was possible from where they were
written. **Port each one to the fork before the next re-sync** — the copy step above overwrites
them — then move it out of this list. Keep the list honest: a fix made here and not in the fork is
a fix that disappears on the next sync and never reaches upstream.

- **Bulk ASCII print path** (2026-10-16, performance). The emulator runs in the session daemon's
  PTY read loop, under the lock that orders delivery, so its speed capped live terminal throughput
  (Release, 120x40: `cat` of a log 3.9 MB/s, coloured output 5.9, a full-screen redraw 11.5).
  `Print` cost a string, a `PrintEventArgs`, an event, a charset dictionary lookup and a
  rune-enumerating width calculation per character.
  - `EscapeSequenceParser.Parse(ReadOnlySpan<char>)`: in the Ground state, scans the longest run
    of 0x20-0x7E (vectorised `IndexOfAnyExceptInRange`) and raises the new `PrintAsciiRun` event
    (`PrintAsciiRunHandler`, in `Events/ParserEvents.cs`) once for it. Everything else is decoded
    with `Rune.DecodeFromUtf16`, the same decoding `EnumerateRunes` did. With no `PrintAsciiRun`
    subscriber, a run is printed through `OnPrint` per character, exactly as before.
  - `InputHandler.PrintAsciiRun`: writes the run row by row — cached one-char strings, width 1,
    current attributes and hyperlink — with the autowrap logic shared with `Print`
    (`WrapIfPending`). Insert mode and any translating charset (DEC line drawing, UK) take the
    per-character `Print` instead.
  - `Terminal.Write(ReadOnlySpan<char>)`, used by `TerminalByteFeed` so a chunk is no longer
    copied into a string first. `Terminal.AsciiFastPath` (internal) switches the bulk path off;
    it exists so the bulk path can be tested cell-for-cell against the per-character reference.
  - Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalAsciiFastPathTests.cs` (named edge
    cases plus a seeded differential fuzz); measured by
    `tests/BeagleTerm.Tests/Perf/PtyScreenThroughputProbe.cs`.

- **CSI dispatch allocates less** (2026-10-16, performance). `EscapeSequenceParser.ShareCsiParams`
  (new, public, default off) hands `Csi` handlers the parser's own `Params` instead of a clone —
  a `Params` and two lists per sequence, more than half of what a colour-heavy stream allocated
  (14.8 -> 6.2 bytes per input byte). `Terminal` turns it on: `InputHandler.HandleCsi` only reads
  its parameters. The one way to break that: a handler of an event a CSI sequence raises (a
  device-status reply, a window op) that synchronously writes back into the SAME terminal
  re-enters the parser and overwrites the outer sequence's parameters. Nothing here does —
  `PtyScreen` subscribes to no terminal events. The CSI identifier for a sequence with no intermediates is a cached
  one-character string instead of a concatenation.
- **Scrollback recycles evicted lines** (2026-10-16, performance). Once scrollback is full,
  `TerminalBuffer.ScrollUp` reuses the line the push is about to evict
  (`BufferLine.ResetToBlank`, internal) instead of allocating a fresh cell array per scrolled
  line — the largest allocation left in the output path, as xterm.js's `CircularList.recycle`
  avoids. Plain scrolling output 28 -> 41 MB/s. Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalScrollbackRecycleTests.cs`.
- **Insert no longer smears the line** (2026-10-16, bug). Insert mode (IRM, `CSI 4 h`) in `Print`
  and ICH (`CSI n @`) in `InsertChars` shifted the line right with a FORWARD copy over an
  overlapping range, so every cell after the cursor became a copy of the one under it:
  `abcdef`, cursor home, IRM, `XY` read `XYaaaaaaaa`. Both now copy back to front
  (`applyInReverse: true`). Readline inserts with ICH when typing mid-line, so a reattach mid-edit
  painted repeated characters. Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalInsertTests.cs`.

- **Colour state** (2026-11-06, bug). OSC 4 / 10 / 11 / 12 were parsed and dropped and the resets
  were empty, so a screen snapshot lost every palette change a program made. They are now stored on
  `Terminal`, cleared by OSC 104 / 110-112 and `Reset()`, answered on query, and emitted by
  `TerminalSerializer` (`IncludeColors`). Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalColorTests.cs`. Ported to the fork as `89a3b62` (feature/byte-feed-and-serializer).

For the fork's `EMULATOR-GAPS.md`: none of these opens a gap; the insert fix closes a silent
rendering defect that was not listed there (add it as fixed when porting).
