# XTerm.NET: what is not implemented

`README.md` says the fork keeps an `EMULATOR-GAPS.md` and that this repository cannot see it. This
file is **derived from the vendored source** (`InputHandler.cs`, `Parser/EscapeSequenceParser.cs`)
as of 2026-11-06, not copied from the fork. Reconcile it with the fork's copy at the next re-sync
and keep whichever is more complete.

Most gaps fail silently: the sequence is accepted, parsed, and dropped. The first column is the
symptom to look for.

| Sequence | Where | Behaviour today | Symptom |
| --- | --- | --- | --- |
| OSC 10/11/12 **query** (`?`) with nothing set | `HandleColorQuery` | Replies with a **hard-coded** white/black/white, via `DataReceived` | The emulator does not know the renderer's theme, so a program that asks for the background colour gets black whatever the theme is, and only if something subscribes to `DataReceived`. `PtyScreen` subscribes to no terminal events. A colour the program itself set is answered correctly. |
| OSC 4 **query** for an entry the program did not change | `HandleColorPaletteChange` | No reply | The theme's palette belongs to the renderer. |
| OSC 52 **set** (clipboard) | `HandleClipboard` | Base64-decoded, then discarded (`TODO`) | A remote program copying to the clipboard has no effect from this emulator. |
| OSC 52 **query** (`?`) | `HandleClipboard` | Always replies empty | Deliberate: reading the clipboard from a remote program is a leak. Do not "fix" it. |
| OSC 1 (icon name) | `HandleOsc` | Ignored | None in practice. |
| OSC 9, 99, 777, 1337 (other than `File=`) and any other OSC | `HandleOsc` | an `XTermTrace` note only (off unless `BEAGLE_XTERM_TRACE=1`) | Not interpreted by the emulator, by design. The raw payload goes out on `Terminal.OscReceived`. The daemon reads OSC 9 / 9;4 / 99 / 777 from the same byte stream (`OscSignals`, from `ManagedProcess.OnOsc`) and turns them into `process:activity` / `process:notify`. The frontend xterm handles OSC 1337 `SetUserVar` (`lib/terminal/user-vars.ts`). Known gap: OSC 99 `d=0` chunks are not joined, so the body notification replaces the title. |
| OSC 133 (shell integration) | `HandleOsc` → `ShellIntegration` | `A` marks the prompt line (`BufferLine.IsPromptStart`). `D;<code>` stores the exit status on the newest awaiting prompt (`BufferLine.ExitStatus`). The status survives a resize reflow, is cleared by an erase, and `TerminalSerializer` re-emits it (4bf0fbf1, 406cd3e4). `B` and `C` are ignored | Command start and the end of input are not recorded. Nothing needs them yet. |
| Kitty keyboard protocol **input** | `KittyKeyboardState` | Flags are tracked per screen and survive a reattach, but key encoding is the renderer's job, and the frontend xterm.js 6 does not encode keys in the kitty protocol | A program that pushes flags still receives legacy key bytes. |
| Mouse modes in a snapshot sent to a non-holder | `TerminalSerializeOptions.IncludeMouseModes` | Off by default. `PtyScreen` turns it on because its only serializer caller (`PtyOutputPump.ResumeAsync`) sends to the current holder | A new caller that sends a snapshot to anything other than the live renderer must leave it off. Otherwise clicks arrive in the program as typed escape sequences. |
| DCS other than sixel (`DCS q`) | `EscapeSequenceParser` → `IDcsHandler` | Offered to `Terminal.Images.SixelHandler`, which refuses anything but a bare `q`; a refused payload is skipped up to ST / CAN / SUB. The `Dcs` event stays `[Obsolete]` | DECRQSS (`DCS $ q`), XTGETTCAP (`DCS + q`) and tmux passthrough get no reply and change nothing. |
| Sixel and iTerm2 inline images (`DCS q`, `OSC 1337;File=…;inline=1`) | `XTerm.Images` | **Not decoded.** Only their pixel size is read (`SixelScanner`, `InlineImageDecoder`), the cursor moves exactly as @xterm/addon-image 0.9.0 moves it in the window (an iTerm2 image with a missing or wrong `size` and a plain TIFF included, which the window's `iterm-image.ts` puts right for the addon), tiles are recorded on the cells they cover, and the raw sequence is kept to re-emit (`TerminalSerializer.SerializeImages`) | Images survive a reattach only while they are wholly on screen: one whose top row scrolled into scrollback, one in scrollback, one that would cover another number of cells at the cell size the screen has now, and any after a column change (images are dropped, not reflowed) are not re-emitted. Without a cell size from the window (`TerminalImages.SetCellSize`) an image moves nothing, as before. A payload over 4 MiB (`MaxCaptureBytes`) is placed but not kept; retention is bounded at 64 images / 8 MiB, oldest first. DA1 does not advertise sixel (attribute 4); the renderer answers that. An inline image whose header is valid but whose file is corrupt may be sized differently from the browser, which decodes the file. Text over part of an image is repainted after it on reattach, which matches the window. |
| Background of a row that scrolls in | `TerminalBuffer.ScrollUp` | Always the default; xterm.js fills it with the active background | A program that scrolls with a colour active has coloured rows in the window and plain ones after a reattach, until it draws them again. |

| SOS / PM / APC strings | `EscapeSequenceParser` | Skipped up to ST / BEL / CAN / SUB, payload discarded | Deliberate: nothing here consumes them, and keeping a payload is an unbounded buffer. |
| An OSC longer than `MaxOscPayloadChars`, more than 4 intermediates, more than 32 params | `EscapeSequenceParser` | Sequence dropped (params past 32 ignored) | Deliberate bounds against hostile output. |
| More than 32 chars of combining marks on one cell; OSC 8 URI over 2083 / id over 250 chars | `InputHandler` | Further marks dropped; link not started | Deliberate bounds (VTE uses the same link limits). |

## Implemented, for contrast

OSC 0/2 (title, raises `TitleChanged`), OSC 7 (cwd, raises `DirectoryChanged`), OSC 8 (hyperlinks,
stored per line, keyed by column: `BufferLine.GetHyperlink`), and the OSC 52 set path up to decoding.

## Fixed, to record when porting to the fork

- Colour state (2026-11-06). OSC 4, 10, 11 and 12 are stored (`Terminal.PaletteOverrides`,
  `ForegroundOverride`, `BackgroundOverride`, `CursorColorOverride`), OSC 104 and 110-112 clear
  them, `Terminal.Reset()` clears them, queries answer with them, and `TerminalSerializer` emits
  them (`TerminalSerializeOptions.IncludeColors`, default on) so a reattach keeps them. Specs are
  `rgb:R/G/B` with 1-4 hex digits per channel, or `#RRGGBB`; anything else is ignored. Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalColorTests.cs`.

- Height change (2026-12-25). Making the terminal lower cut the newest lines when the scrollback was full, and otherwise
  left the cursor on another line than xterm.js; so did making it taller. See `README.md`, "Local modifications".

- ED 3 (2026-12-25). `CSI 3 J` blanked the screen and kept the scrollback, the opposite of xterm.js. It now drops the lines
  above the screen and leaves the screen and the cursor; on the alternate screen, which has none, it does nothing. See
  `README.md`, "Local modifications". Covered by `tests/BeagleTerm.Tests/SessionServer/PtyScreenEraseScrollbackTests.cs`.

- Blanks at the end of a row in a snapshot (2026-12-28). Their background, underline and inverse were left out, so a reattach
  lost the colour of status bars. See `README.md`, "Local modifications". Covered by
  `tests/BeagleTerm.Tests/SessionServer/ScreenSnapshotReattachTests.cs`.

- Insert mode (`CSI 4 h`) and ICH (`CSI n @`) shifted a line with a forward overlapping copy and
  smeared the line (`abcdef` + `XY` read `XYaaaaaaaa`). Fixed 2026-10-16; see `README.md`, "Local
  modifications".

- Parser bounds and terminators (2026-11-13): SOS/PM/APC never ended (everything after one was
  swallowed); `ESC \` after a DCS printed a `\`; ESC intermediates leaked into the next ESC
  sequence (`ESC ( 0` `ESC 7` reset G0); a combining mark dropped its cell's hyperlink; huge
  params wrapped negative. See `README.md`, "Local modifications", "Hostile input is bounded".

- Alternate buffer lifetime (2026-11-14). The alternate buffer is created on first use and
  released on leaving mode 1049 and on `Reset()` (RIS). Behaviour differences, all toward xterm:
  each `CSI ? 1049 h` now enters a FRESH alternate buffer, so state a previous full-screen program
  left on it — a scroll region (DECSTBM), line attributes, a cursor saved with DECSC
  while in the alternate screen — no longer carries into the next one (the visible contents never
  did: 1049 clears on entry); and RIS no longer leaves the old alternate screen's contents behind
  for a later `CSI ? 47 h`. Modes 47 and 1047 keep their alternate buffer across switches as
  before. See `README.md`, "Local modifications", "Cell memory and print-path allocation".

- Control codes (2026-11-28). Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalControlCodeTests.cs`.
  - **Colon sub-parameters.** `Params` keeps sub-params per parameter (at most 32 per sequence; an empty one is -1). The parser used to drop the `:`, so `CSI 4:3 m` read as SGR 43 (a yellow background). SGR now takes `4:0`..`4:5` (underline styles) and the T.416 colon forms of 38/48/58 (`2::r:g:b`, `2:r:g:b`, `5:n`). The semicolon forms are unchanged.
  - **Exact CSI identifiers.** `ToCsiCommand` used to strip the `?`/`>`/`<`/`=` prefix and the intermediates, which caused three bugs:
    - `CSI > 4;2 m` (modifyOtherKeys) ran as SGR;
    - the kitty keyboard sequences `CSI > 1 u`, `CSI < u`, `CSI = 1;1 u` and `CSI ? u` ran as restore-cursor;
    - `CSI > q` (XTVERSION) and `CSI 1 q` (DECLL) ran as DECSCUSR.

    Identifiers are now matched exactly, and an unknown prefixed sequence is ignored. DECSCUSR is `" q"` only.
  - **DECRQM.** `CSI ? n $ p` and `CSI n $ p` reply `$y` for the tracked modes (0 for an unknown mode).
  - **Plain ESC sequences.** DECKPAM / DECKPNM (`ESC =` / `ESC >`) set `ApplicationKeypad`. An ESC final now dispatches only when there are no intermediates, which also fixes `ESC # 8` (DECALN) running DECRC.
  - **Kitty keyboard flags.** `KittyKeyboardState` holds them, one stack per screen, bounded at 16 entries. The alternate screen's stack is reset with the buffer.
  - **Mouse.** Mode 1016 (SGR pixels) is tracked.
  - **RIS.** `Reset()` now clears the mouse modes, focus events, the cursor shape and the kitty flags.
  - **DECSTBM.** A region of fewer than two rows is ignored, and a bottom of 0 or past the screen means the last row (xterm.js).
  - **Attributes.**
    - SGR 21 is a double underline (it was bold-off).
    - SGR 53/55 set and clear overline.
    - SGR 58/59 set and reset the underline colour.
    - The underline style and colour are packed into spare bits of `AttributeData`'s three ints (layout in `AttributeData.cs`), so `BufferCell` stays 24 bytes.
    - An erase fills with the background only, not the underline colour.
  - **Snapshot.**
    - `TerminalSerializer` emits underline styles (`4:N`), the underline colour (`58:5:n` / `58:2::r:g:b`), focus events (1004), DECKPAM, DECSCUSR (when the program chose a shape), the kitty flags (as a push), and the scroll region plus origin mode with the cursor placed again after them.
    - With `IncludeMouseModes` it also emits the mouse tracking mode and encoding (9/1000/1002/1003, 1005/1006/1015/1016).

- Inline images (2026-11-29). The parser streams a DCS payload to an `IDcsHandler` and an
  `OSC 1337;File=` payload to an `IOscStreamHandler` instead of discarding the first and dropping
  the second at `MaxOscPayloadChars`; both are bounded by their consumer. DECSET 80 (sixel display
  mode, `TerminalImages.SixelScrolling`) is tracked and re-emitted, and DECSTR / RIS reset it.
  Covered by `tests/BeagleTerm.Tests/SessionServer/TerminalImageTests.cs`.

## Deliberate divergences from xterm

- **Nested alternate screens** (2026-12-07). xterm has one alternate screen and no stack: when a
  full-screen program starts another (vim from less, an agent opening `$EDITOR`, a pager inside a
  TUI), the inner program's `CSI ? 1049 l` returns to the MAIN screen, and the outer program's frame
  is gone until it redraws — which a program that drew once never does. This emulator stacks them
  (`Terminal.AltScreenStack.cs`) — but only for GENUINE nesting. Each alternate screen has an owner,
  the program that entered it, named by the host (`Terminal.ScreenOwners`; the daemon's
  `PtyScreenOwners` names the youngest live process of the PTY's foreground process group, by pid
  and start time — the group alone cannot tell less from the vim it runs through `system()`).
  Entering 47 / 1047 / 1049 while in the alternate screen, by a program that is NOT the owner while
  the owner is still alive, saves the active one — cells, cursor, DECSC, scroll region, kitty flags, the modes the outer program set
  (cursor keys, keypad, bracketed paste, mouse, focus, cursor visibility and shape, origin,
  wraparound, insert, reverse video, sixel scrolling), and its images — and enters a FRESH alternate
  screen, as each first `CSI ? 1049 h` does (see "Alternate buffer lifetime" below); the nested
  entry saves no cursor, so the outer program's DECSC and the main screen's 1049 cursor are both
  kept. The matching exit, whatever its mode, brings the saved layer back and restores those modes.
  Leaving with nothing saved is exactly the single alternate screen: 47 / 1047 / 1049 behave per
  mode as before.
  - **Re-entry is not nesting.** The owner entering again (`tput smcup` twice in one script, a
    curses program calling `initscr` again, a redraw that re-asserts the mode), or anyone entering
    after the owner has exited, gets xterm's one screen — cleared or reused, nothing pushed. A naive
    stack left such a program a stale layer between its one exit and the shell, which is worse than
    xterm. With no owner source (Windows' ConPTY, macOS, tests) or an owner that cannot be named,
    nothing is ever stacked.
  - **Which exit pops.** The active screen's owner leaving pops one layer. So does any exit while
    the active owner is already dead: vim writes its exit and is gone microseconds later, so the
    bytes are often parsed after it. (That is indistinguishable from vim having been KILLED without
    leaving and less then leaving; that rarer case shows less's last frame instead of the shell,
    until something redraws.) The owner of a saved layer leaving removes its layer and everything
    above it. Any other exit is the old one, to the main screen.
  - **A saved layer whose owner has exited is dropped**, checked at every alternate-screen switch.
  - **A transient child can be named the owner.** If the outer program has a short-lived child
    running (a `sleep`, a `git` call) when its entry is read, that child is the youngest process of
    the group and becomes the owner; once it exits, a genuinely nested entry reads as re-entry and
    gets xterm's single screen. That is the safe direction — never a stale layer.
  - **A blank alternate screen is not saved**: there is nothing to bring back.
  - **Bounds.** At most 8 saved layers (`MaxSavedAltScreens`) and 1,000,000 cells across them
    (`MaxSavedAltScreenCells`); past either the OLDEST is dropped and `AltScreenLayerDropped` says
    why (the daemon logs it). The exit that would have shown a dropped layer shows the main screen,
    as before. RIS drops every layer.
  - **Renderers cannot stack.** xterm.js drops to its main screen on the inner exit. The daemon
    repaints the window from this screen when a layer comes back (`AltScreenLayerRestored` →
    `PtyOutputPump`, the same RIS + screen repair a gap gets), with the normal screen painted under
    the alternate one (`TerminalSerializeOptions.IncludeNormalUnderAlternate`) so the window still
    has the shell to return to.
  - Saved layers are resized with the terminal, not reflowed, like the active alternate screen.

## Rule for new entries

Add a row when you find a sequence that is accepted and dropped. Name the function, say what it
does instead, and say what a user would see. If the gap is deliberate, say so, so the next reader
does not close it.
