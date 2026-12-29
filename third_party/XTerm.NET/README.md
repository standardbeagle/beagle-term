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
  from any redraw. (Locally the link has since moved out of the cell onto the line,
  `BufferLine.GetHyperlink`; see "Local modifications".)
- **`Terminal.OscReceived`** — the raw payload of every OSC sequence, before built-in handling, so a
  host can act on notifications/progress/app state the emulator draws nothing for.
- **`Terminal.FullReset`** — raised after RIS (never DECSTR), in stream order with `OscReceived`, so a
  host can drop state a full reset ends (the daemon's OSC 7501 program-status records).
- **Reflow on resize** — width changes clipped long lines and left wrapped ones broken at the old
  margin.
- **A narrower width keeps the whole row** — a line that is clipped rather than reflowed (the alternate screen) keeps the
  cells beyond the margin for `BufferLine.WholeText()`, until the row is drawn anew up to there. The line itself is cut as before.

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

- **`XTermTrace` instead of `Debug.WriteLine`** (2026-12-21). `InputHandler`'s seventeen notes on sequences it does
  not handle ("Unknown OSC sequence: 7501", mode switches) went to `Debug.WriteLine`, which a Debug build on Linux and
  macOS sends to syslog when no debugger is attached: about 680 journal lines per test run of the host app. They now
  go to `XTermTrace.Sink` (new, `XTermTrace.cs`), null by default, in which case nothing is formatted. The daemon wires
  it to its log when `BEAGLE_XTERM_TRACE=1`. Covered by `tests/BeagleTerm.Tests/SessionServer/XTermTraceTests.cs`.

- **A resize resets the scroll region** (2026-12-27). Like xterm.js, `TerminalBuffer.Resize` and `ReflowToWidth` reset
  DECSTBM to the full screen when either dimension changes. A same-size request keeps the region.
  Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalHeightChangeTests.cs`.

- **A height change keeps the cursor's line** (2026-12-25). `TerminalBuffer.Resize` moves the screen within the lines as
  xterm.js does (`ChangeHeight`). Made lower with a full scrollback, it cut the newest lines, the prompt among them; with
  room left, and when made taller, the cursor came to stand on another line. The place saved with DECSC moves along, and
  `Trimmed` is raised for lines the scrollback gave up. Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalHeightChangeTests.cs`.

- **A wrap mark ends** (2026-12-25). A line feed to a row, and an erase of it, clear `IsWrapped`, as xterm.js does
  (`Terminal.LineFeed`, `InputHandler.EraseInDisplay`, `EraseInLine`). The mark stayed, so a reflow joined two lines and moved
  the cursor. Covered by `tests/BeagleTerm.Tests/SessionServer/PtyScreenStaleWrapTests.cs`.

- **Bulk ASCII print path** (2026-10-16, performance). The emulator runs in the session daemon's
  PTY read loop, under the lock that orders delivery, so its speed capped live terminal throughput
  (Release, 120x40: `cat` of a log 3.9 MB/s, coloured output 5.9, a full-screen redraw 11.5).
  `Print` cost a string, a `PrintEventArgs`, an event, a charset dictionary lookup and a
  rune-enumerating width calculation per character.
  - `EscapeSequenceParser.Parse(ReadOnlySpan<char>)`: in the Ground state, scans the longest run
    of 0x20-0x7E (vectorised; `IndexOfAnyExcept` over a `SearchValues<char>` since 2026-11-14) and raises the new `PrintAsciiRun` event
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

- **Hostile input is bounded** (2026-11-13, robustness). The emulator runs on every PTY's read
  loop in the daemon, so a program that writes an unterminated or oversized sequence could grow its
  memory without limit or make each byte cost work proportional to what came before. Following
  xterm.js's parser conventions:
  - `EscapeSequenceParser`: OSC payload capped at `MaxOscPayloadChars` (1 Mi chars); an overflowing
    OSC is dropped, not dispatched, and its builder is released (`ClearOsc` keeps at most 4 KiB of
    capacity). `OscPut` appends chars directly instead of a string per byte. OSC also ends on C1
    ST (0x9C), and CAN / SUB abort it without dispatch. CAN / SUB abort any sequence to Ground.
  - `SosPmApcString` had no exit: it now ends on ST (ESC \ or 0x9C), BEL, CAN or SUB and keeps
    nothing. DCS (still not interpreted) ends the same way, and the `\` of its `ESC \` no longer
    prints.
  - Intermediates (`_collect`) are capped at `MaxCollectChars` (4); a sequence that overflows them
    is dropped. They are now cleared on entering the Escape state too — before, `ESC ( 0` then
    `ESC 7` dispatched as `(7` (resetting G0) and a run of charset designations grew `_collect`.
  - `Params`: at most `MaxLength` (32) parameters, further ones ignored; values saturate at
    `MaxValue` (2^30 - 1) instead of overflowing negative.
  - `InputHandler`: a cell holds at most `MaxCellContentChars` (32) chars of base + combining
    marks, further marks are dropped (each append copied the whole cell: O(n^2)); a combining mark
    no longer drops the cell's `Hyperlink`. OSC 8 URIs over `MaxHyperlinkUriChars` (2083) and ids
    over `MaxHyperlinkIdChars` (250) are refused (VTE's limits). ICH / ECH counts are clamped to
    the columns left.
  - Internal test seams: `EscapeSequenceParser.OscBufferCapacity`, `CollectLength`, `ParamCount`,
    `State`. Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalHostileInputTests.cs`.

- **Cell memory and print-path allocation** (2026-11-14, memory). Every daemon PTY in both
  id-spaces holds a `PtyScreen` (200x50 + 500 lines of scrollback is ordinary) for its whole life,
  and the emulator ran on every chunk of output. Measured with the probe below (Release, 200x50,
  scrollback 500, retained bytes per terminal; allocated bytes per terminal fed the stream twice,
  second pass counted):

  | | before | after |
  | --- | ---: | ---: |
  | `BufferCell` | 40 B | 24 B |
  | retained, empty screen | 816,738 | 252,594 |
  | retained, 560 lines of ASCII | 4,858,754 | 2,704,510 |
  | retained, 560 lines of TUI (box drawing, braille, accents, colour) | 6,258,256 | 2,702,188 |
  | retained, the same plus one `vim` (`?1049h` ... `?1049l`) | 6,379,276 | 2,697,820 |
  | allocated, 1 MB full-screen TUI redraw | 10,281,544 (9.79 B/B) | 408-776 (0.00) |
  | allocated, 1.3 MB scrolling TUI lines | 24,626,800 (18.74 B/B) | 0 |
  | allocated, 1 MB plain ASCII | 240,000 (0.24 B/B) | 0 |

  - **The hyperlink left the cell.** `BufferCell.Hyperlink` cost a reference on every cell to hold
    null on nearly all of them. It now lives on the line, keyed by column, in a `string?[]` that
    exists only on a line some link has touched: `BufferLine.GetHyperlink` / `SetHyperlink` /
    `HasHyperlinks`, and `SetCell(int, ref BufferCell, string?)` to write both. The indexer
    setter and the two-argument `SetCell` CLEAR the column's link (a cell value no longer carries
    one). Links travel with their cells through `CopyCellsFrom` (ICH, DCH, IRM), `Resize`
    (truncated with their columns), `Clone` / `CopyFrom`, and reflow
    (`TerminalBufferReflow.LogicalLine.Links`); `Fill` (ED, EL, ECH) drops them and a whole-line
    fill drops the table; `ResetToBlank` (a recycled scrollback line) drops the table.
    `TerminalSerializer` reads them from the line. `BufferCell.Equals` / `GetHashCode` no longer
    include a link, so code that coalesces runs must compare `GetHyperlink` too, as the serializer
    does.
  - **Width packed with the code point.** `Width` and `CodePoint` are now properties over one int
    (code point in the low 24 bits — every scalar value fits — width in the high 8). Same API;
    they are no longer fields, so they cannot be passed by `ref`.
  - **Shared content strings** (`Buffer/CellStrings.cs`, internal). One string per character for
    U+0000-00FF and U+2000-28FF (General Punctuation through Braille: box drawing, block
    elements, geometric shapes, arrows), populated on first use and published with
    `Interlocked.CompareExchange`, so every cell and every terminal in the process with that
    character holds the same instance. A one-char string is 24 bytes, as much as the cell. Used by
    the print path, `BufferCell(int, ...)`, `Charsets.TranslateChar` (which also no longer
    allocates when no mapping applies) and the classic `Print` event. CJK and emoji are allocated
    as before.
  - **Allocation-free parser events.** `EscapeSequenceParser` gains `PrintCodePoint`,
    `ExecuteCode`, `CsiSequence` and `EscSequence` (delegates in `Events/ParserEvents.cs`),
    raised beside the classic `Print` / `Execute` / `Csi` / `Esc`, whose `EventArgs` are only
    allocated when they have a subscriber. `Terminal` subscribes to the new ones only; the
    classic events still fire for any other subscriber. `InputHandler.PrintCodePoint(int)` is the
    per-character print (and the reference the ASCII fast-path tests compare against);
    `Print(string)` remains, on the same helpers. Combining marks are appended from the stack.
    ESC identifiers and `?`-prefixed CSI identifiers come from cached strings.
  - **Two per-sequence allocations removed.** `CsiCommandExtensions.ToCsiCommand` called
    `TrimStart('?', '>')` — a `params char[]` on every CSI sequence received, plus the trimmed
    substring for private modes — and now skips the prefix by index and looks one-character
    identifiers up in an array. The DECSET/DECRST handlers' `Enum.IsDefined(typeof(TerminalMode),
    mode)` boxed the mode; they use the generic overload.
  - **The Ground-state run scan uses `SearchValues<char>`.** `IndexOfAnyExceptInRange(' ', '~')`
    allocated 96 B on every call that found a non-printable char when run under the vstest host
    (0 B in a console app loading the same assembly; cause not pinned down), and the scan runs
    once per control char, escape and non-ASCII char: the TUI redraw measured 4.1 MB per 268 KB
    in the test host against 408 B in the console. `IndexOfAnyExcept(SearchValues)` vectorises
    the same way and measured 0 B in both, so the allocation test holds under `tman testf` too.
  - **The alternate buffer is lazy and released.** `Terminal` created a full alternate
    `TerminalBuffer` in its constructor, kept for the terminal's life by every shell that never
    runs a full-screen program. It is now created by the first `SwitchToAltBuffer` (at the current
    size) and dropped by `ReleaseAltBuffer` (internal) on leaving mode 1049 — whose entry clears
    the alternate screen, so nothing visible is lost — and by `Reset()`. Modes 47 and 1047 keep
    it, since their alternate screen is not cleared on entry. `HasAltBuffer` (internal) is the
    test seam. See EMULATOR-GAPS.md, "Fixed", for the behaviour difference.
  - Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalCellMemoryTests.cs` (struct size,
    link survival through scroll / recycle / reflow / ICH / DCH / IRM / erase, shared strings and
    their thread safety, event equivalence, an allocation bound, the alternate buffer's lifetime)
    and `TerminalSerializerGoldenTests.cs` (a mixed screen serialized to the bytes captured before
    the change). Measured by `tests/BeagleTerm.Tests/Perf/PtyScreenMemoryProbe.cs`.

- **Nested alternate screens** (2026-12-07, deliberate divergence from xterm). Entering mode
  47 / 1047 / 1049 while already in the alternate screen saves the active one as a layer and starts
  a fresh one; the matching exit brings the layer back instead of the main screen
  (`Terminal.AltScreenStack.cs`: `TryPushAltScreenLayer` / `TryPopAltScreenLayer`, called from the
  mode handlers in `InputHandler`), only when a different, live program enters
  (`Terminal.ScreenOwners` / `IScreenOwnerSource` / `ScreenOwner`, supplied by the host; none set
  means nothing is ever stacked), and an exit pops only for the layer's owner. A layer is the buffer itself (cells, cursor, scroll region,
  DECSC), the kitty keyboard flags, the modes the outer program set, the attribute the cursor wrote
  with and its images (`TerminalImage.Layer` replaces the old bool; `Alternate` is now `Layer != 0`).
  A blank alternate screen is not saved. Bounded at `MaxSavedAltScreens` (8) and
  `MaxSavedAltScreenCells` (1,000,000 cells) across the saved layers, oldest dropped and announced
  (`AltScreenLayerDropped`); RIS and leaving to the main screen drop them all. A restore raises
  `AltScreenLayerRestored`, which the daemon turns into a repaint of the window.
  `TerminalSerializeOptions.IncludeNormalUnderAlternate` (off by default, so the golden bytes are
  unchanged) paints the normal screen and its scrollback before `CSI ? 1049 h`, so a repaint or
  attach in the alternate screen leaves the receiver a main screen to return to. See
  EMULATOR-GAPS.md, "Nested alternate screens". Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalAltScreenStackTests.cs`.

- **`TerminalSerializer.SerializePastRows`** (2026-12-24, addition). The last rows of the normal screen, also under an
  alternate one, as text and SGR alone: no links, marks, images, modes or cursor. `WriteLineCells` gained a `links` switch
  for it; `Serialize` is unchanged. Covered by `tests/BeagleTerm.Tests/Shutdown/PastTextTests.cs`.

- **ED 3 erases the scrollback** (2026-12-25, fix). `CSI 3 J`, which `clear` sends, blanked the screen and left the lines above
  it. It now drops those lines (`TerminalBuffer.ClearScrollback`) and leaves the screen, as xterm does. `CircularList.TrimStart`
  lets go of what it drops. Covered by `tests/BeagleTerm.Tests/Shutdown/PastTextTests.cs`.

- **A snapshot keeps what blanks at the end of a row show** (2026-12-28, fix). `TerminalSerializer` stopped at the last cell with a
  glyph, so status bars and block pictures came back without their colour. A background is now sent as an erase
  (`EraseTrailingBlanks`), an underlined or inverse blank as a space (`WrittenLength`); `BufferLine.GetTrimmedLength`, which
  reflow uses, is unchanged. No line break is sent while a background is active, because xterm.js fills the row that scrolls in
  with it, and a wrapped row of blanks no longer disappears. `SerializePastRows` is unchanged. Covered by
  `tests/BeagleTerm.Tests/SessionServer/ScreenSnapshotReattachTests.cs`.

For the fork's `EMULATOR-GAPS.md`: none of these opens a gap; the insert fix closes a silent
rendering defect that was not listed there (add it as fixed when porting).
