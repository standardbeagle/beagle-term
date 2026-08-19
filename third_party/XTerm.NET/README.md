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

Four changes on top of upstream, each a separate commit so they can be sent upstream
independently:

- **`TerminalByteFeed`** — stateful UTF-8 decoding across chunk boundaries. `Terminal.Write` takes
  a string, but a PTY delivers bytes split at arbitrary offsets, and
  `Write(Encoding.UTF8.GetString(chunk))` corrupts every multi-byte sequence that straddles a read.
- **`TerminalSerializer`** — renders current state as replayable escape sequences. Screen-sized
  rather than history-sized, which is what attach needs.
- **`BufferCell.Hyperlink`** — OSC 8 was raised as an event and never stored, so links vanished
  from any redraw.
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

**None beyond the fork.** Everything in this directory matches the fork commit named above; the
only file that differs from the fork is `XTerm.NET.csproj`, replaced because upstream's packs a
NuGet package and references `../../README.md` and `../../icon.png`, neither of which exists here.

Keep it that way. A fix made here and not in the fork is a fix that disappears on the next sync
and never reaches upstream.
