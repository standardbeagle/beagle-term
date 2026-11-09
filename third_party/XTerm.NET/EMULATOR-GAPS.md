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
| OSC 9, 777, 1337 and any other OSC | `HandleOsc` | `Debug.WriteLine` only | Not interpreted. The raw payload is still delivered by `Terminal.OscReceived`, which is how a host reacts to notifications, progress or prompt marks. |
| OSC 133 (shell integration) | `HandleOsc` → `ShellIntegration` | Only `A` (prompt start) is kept: `BufferLine.IsPromptStart`, re-emitted by `TerminalSerializer`. `B`, `C` and `D;<code>` are ignored | Command-end status is not recorded anywhere. A resize that reflows a line drops its mark. |
| DCS (device control strings) | `EscapeSequenceParser` | **Not parsed.** The event is `[Obsolete]`, kept for source compatibility | Sixel, DECRQSS and tmux passthrough do nothing. |

## Implemented, for contrast

OSC 0/2 (title, raises `TitleChanged`), OSC 7 (cwd, raises `DirectoryChanged`), OSC 8 (hyperlinks,
stored per cell), and the OSC 52 set path up to decoding.

## Fixed, to record when porting to the fork

- Colour state (2026-11-06). OSC 4, 10, 11 and 12 are stored (`Terminal.PaletteOverrides`,
  `ForegroundOverride`, `BackgroundOverride`, `CursorColorOverride`), OSC 104 and 110-112 clear
  them, `Terminal.Reset()` clears them, queries answer with them, and `TerminalSerializer` emits
  them (`TerminalSerializeOptions.IncludeColors`, default on) so a reattach keeps them. Specs are
  `rgb:R/G/B` with 1-4 hex digits per channel, or `#RRGGBB`; anything else is ignored. Covered by
  `tests/BeagleTerm.Tests/SessionServer/TerminalColorTests.cs`.

- Insert mode (`CSI 4 h`) and ICH (`CSI n @`) shifted a line with a forward overlapping copy and
  smeared the line (`abcdef` + `XY` read `XYaaaaaaaa`). Fixed 2026-10-16; see `README.md`, "Local
  modifications".

## Rule for new entries

Add a row when you find a sequence that is accepted and dropped. Name the function, say what it
does instead, and say what a user would see. If the gap is deliberate, say so, so the next reader
does not close it.
