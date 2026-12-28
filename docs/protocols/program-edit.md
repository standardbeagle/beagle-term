---
title: "Program Open/Edit Protocol"
status: draft
revision: "0.1"
---

# Program Open/Edit Protocol

A way for a program running in a terminal to ask the terminal to show
the user a file, or to have the user edit a file and wait until they are
done. It covers the `$EDITOR` case (`git commit`, `crontab -e`, an
agent's external editor, an agent asking the user to revise a plan)
without starting a full-screen editor in the program's terminal, and
without moving the file's content off the host it lives on.

It is a companion to the [Program Question Protocol](program-question.md)
and uses the same endpoint, token, framing, attribution and lifecycle
rules. This document defines only what differs. Where it is silent,
the Program Question Protocol applies, with "round" read as "edit
round".

```
# git commit, with EDITOR set to a protocol client. The terminal offers the
# file to the user; the reply comes when they close it.
→ {"jsonrpc":"2.0","id":1,"method":"edit.request","params":{"token":"…","app":"git","path":"/home/me/src/app/.git/COMMIT_EDITMSG","title":"Commit message","bind":"process","pid":48121,"wait":true}}
← {"jsonrpc":"2.0","id":1,"result":{"id":"e_Vq8Lr2mZtYc4Hn0p","state":"saved","path":"/home/me/src/app/.git/COMMIT_EDITMSG","hash":"5b1f…","bytes":214,"createdAt":"…","closedAt":"…"}}
```

**Note:** BeagleTerm is the first implementation (see
[Appendix A](#appendix-a-beagleterm-reference-implementation)). The
protocol itself is generic.

This document is a **draft, revision 0.1**. Like the Program Question
Protocol, we intend to offer it to the authors of OSC 7501 and 7577 once
it has settled.

## Overview

Two things a program can ask for:

- **Open** (`edit.open`): "show the user this file, range, or diff". It
  is report-only. The terminal acknowledges it, and the program never
  learns whether the user looked. The terminal **offers** it, for example
  as a marker on the program's terminal or an entry in a list that the
  user clicks. It never pops a viewer over the terminals on its own. This
  generalizes OSC 8 file links with a line or range, a diff, and a title,
  and makes the request authenticated and attributed.
- **Edit** (`edit.request`): "let the user edit this file, and tell me
  when they are done". The terminal offers it, the user edits in the
  terminal's own editor, and the reply says `saved` (with the new hash
  and size), `cancelled`, or `conflict`. The terminal reads and writes
  the file **on the program's host**, using its own file access there.
  The reply carries a hash, not the content, unless the program asks for
  the content inline.

## Conventions

As in the Program Question Protocol. In addition:

The program's **host** is the machine where the program's
pseudo-terminal runs, which is where the token was issued. On a terminal
with a session server on a remote host, it is that remote host, not the
machine that draws the user interface.

A **hash** is the SHA-256 of a file's exact bytes, as 64 lowercase
hexadecimal characters.

## Transport and trust

Shared with the Program Question Protocol: the same
`PROGRAM_QUESTION_SOCKET` endpoint and `PROGRAM_QUESTION_TOKEN`, the same
framing, the same per-request `token`, the same `bad-token` behavior, and
the same rules for handling the token, remote programs, and nested
multiplexers. A terminal that implements this protocol implements the
Program Question Protocol's transport. It does not have to implement
questions.

The shared `hello` reports this protocol under `protocols.edit`:

```json
{ "terminal": "BeagleTerm",
  "protocols": {
    "question": { "revision": "0.1", "kinds": ["choice", "multi", "text", "confirm"], "limits": {} },
    "edit": { "revision": "0.1", "views": ["file", "diff"], "diffAgainst": ["path", "git"],
              "limits": { "editBytes": 1048576, "inlineBytes": 1048576, "open": 8 } } } }
```

`diffAgainst` lists the kinds of `against` the terminal accepts. `path`
is always present. `git` is present when the terminal can read Git
revisions on the program's host.

A program finds out whether the protocol is supported in the same way as
for questions: both variables are set, and `hello` lists `edit` under
`protocols`. A terminal that does not implement edits answers `edit.*`
methods with JSON-RPC -32601.

## Paths

**A program can only name files on its own host that the user can access
there.**

- `path` is an absolute path on the program's host, in that host's
  syntax. Relative paths are refused (`bad-request`). The client
  resolves them against its own working directory, which the terminal
  does not reliably know.
- There is no cross-host path and no host field. A program on a remote
  host names a remote path, and that path is resolved on the remote
  host. The terminal never resolves a path on the machine that draws the
  user interface unless the program also runs there.
- The terminal reads and writes the file **as the terminal's user on the
  program's host**, with no elevated rights. A program running under
  `sudo` inside the terminal cannot use the terminal to read or write
  files the user cannot. The terminal gives the program nothing it
  could not already do itself, because a program with the token runs as
  that user.
- **Symlinks are resolved on the host.** The terminal opens the final
  target and then checks the opened handle, not the path, so a link
  swapped between the check and the open cannot redirect it. It MUST
  refuse (`not-permitted`) a target that is owned by a different user,
  that is not a regular file (devices, FIFOs, sockets, directories), or
  that it cannot open with the user's own rights. A diff `against` path
  follows the same rules.
- The terminal SHOULD show the resolved path, and the host when it is
  not local, in the offer and in the editor. Then a request for
  `~/.ssh/config` cannot pass itself off as `notes.md`.

## Methods

| Method | Purpose |
| --- | --- |
| `hello` | Shared with the Program Question Protocol. See above. |
| `edit.open` | Offer a file, range or diff to the user. Report-only. |
| `edit.request` | Ask the user to edit a file. Can wait for the outcome. |
| `edit.wait` | Get an edit round's state, waiting up to a timeout. |
| `edit.withdraw` | Take back an open offer or edit round. |
| `edit.list` | This token's open offers and edit rounds, and recent records. |

`edit.wait`, `edit.withdraw` and `edit.list` behave exactly like their
`question.*` counterparts.

### `edit.open`

| Key | Value | Notes |
| --- | --- | --- |
| `token` | string | Required. |
| `path` | absolute path | Required. See [Paths](#paths). |
| `view` | `file` \| `diff` | Default `file`. |
| `against` | `{"path": …}` or `{"git": "<revision>"}` | Required when `view` is `diff`. The other side of the diff: a second path on the same host, or a revision of `path` in the Git repository that contains it. `git` is accepted only if `hello` lists it in `diffAgainst`. The revision is any name `git rev-parse` accepts, and the terminal resolves it in the repository that contains `path`, on the program's host, without running hooks or changing the repository. |
| `line`, `column` | integers ≥ 1 | Optional. Where to place the cursor or scroll to. |
| `range` | `{"start":{"line","column"},"end":{"line","column"}}` | Optional. A span to highlight. It is inclusive of `start` and exclusive of `end`. |
| `title` | text, 1–200 characters | Optional. What the offer says, such as "Failing test" or "Proposed plan". Defaults to the file name. |
| `app` | as for questions | Recommended. |
| `key` | as for questions | Optional. Replaces this owner's open offer with the same key, so a program that follows a moving location keeps one offer rather than piling them up. |

It may be sent as a JSON-RPC notification (no `id`), in which case
nothing comes back. With an `id`, the reply is `{"id": "<offer id>"}`, or
an error if the request is invalid (`bad-request`, `not-permitted`,
`not-found` when the file does not exist, `rate-limited`).

The terminal MUST NOT read the file until the user acts on the offer,
except to check that it exists and is permitted. An offer lasts until the
user opens or dismisses it, the program withdraws it, or the owner ends.
Binding follows the question rules, with `connection` as the default.
A program that sends an offer and exits at once uses `bind: process`, or
accepts that the offer ends with the program.

### `edit.request`

| Key | Value | Notes |
| --- | --- | --- |
| `token` | string | Required. |
| `path` | absolute path | Required. The file must exist. A program that wants a new file creates it, possibly empty, before asking, as `git` does with `COMMIT_EDITMSG`. |
| `line`, `column` | integers ≥ 1 | Optional. The initial cursor. |
| `title`, `app`, `key`, `thread` | as for questions | `title` is required here: the user needs to know what they are being asked to write. |
| `body` | markdown, as for questions | Optional instructions shown beside the editor ("Edit the plan; delete steps you do not want"). |
| `baseHash` | hash | Optional. The hash the program expects the file to have now. If the file differs when the terminal first reads it, the request fails with `conflict` at once. |
| `inline` | boolean | Default `false`. When true, an outcome of `saved` also carries `content`, the saved text, if it fits within `limits.inlineBytes`. Otherwise the reply carries `inlineOmitted: true`, and the program reads the file itself. |
| `expires`, `bind`, `pid`, `wait` | as for questions | `bind: process` is what an `$EDITOR` shim uses. |

Reply: the edit round's [state](#edit-round-state). Without `wait`, it
is `open` at once.

**Files the terminal edits are text.** The terminal MUST refuse
(`binary`) a file that contains a NUL byte or is not valid UTF-8, or that
is larger than its `editBytes` limit (`too-large`). It MUST preserve what
the user did not change: line endings, a byte-order mark, and the
presence or absence of a final newline.

## The edit

1. **Offer.** The terminal offers the edit round, attributed as a
   question is: program, terminal, host, and the resolved path. It
   follows the question presentation rules: outside the grid, no focus
   stealing, and never out of the user's reach while open. **A terminal
   MUST NOT open the editor on its own,** even when the request comes
   from the terminal the user is typing in. The user opens it from the
   offer. The terminal SHOULD make that one deliberate act, such as one
   click on the marker on the asking terminal, or one keyboard shortcut.
2. **Open.** When the user opens it, the terminal reads the file on the
   host and records its hash as the **base hash**.
3. **Edit.** The user edits in the terminal's editor. Unsaved changes are
   a **draft**.
4. **Save.** On each save the terminal checks that the file's current
   hash still equals the base hash. If it does, the terminal writes the
   file, and the new hash becomes the base. If it does not, someone else
   changed the file. The terminal tells the user and offers to overwrite,
   reload, or keep editing. It MUST NOT overwrite unless the user
   explicitly chooses to.
   The write MUST NOT leave a partial file. The terminal writes and
   flushes the new content in a way that replaces the old content
   atomically, and keeps the file's mode and owner.
5. **Close.** The edit round ends when the user closes the editor, as
   `code --wait` ends when its tab closes:

| Outcome | When | Fields |
| --- | --- | --- |
| `saved` | The user saved at least once in this round. | `hash`, `bytes` of the last save, and `content` if `inline` applies. |
| `cancelled` | The user closed the editor without saving, or dismissed the offer. | None. |
| `conflict` | The file changed underneath, and the user closed without overwriting. Their text stays a draft. | `hash`: the file's current hash. |
| `withdrawn`, `expired`, `owner-gone` | As for questions. | None. |

The outcome is final and recorded before it is reported, with the same
at-least-once, idempotent delivery as a question's answer.

### Drafts

A draft is the user's work. It is not the program's.

- A draft MUST survive a restart of the user interface. It SHOULD survive
  a restart of the terminal application, where the terminal can persist
  it, and it is stored so that only the user can read it.
- If the owner ends mid-edit (`owner-gone`), the editor stays open, or
  stays recoverable, with the draft. It is shown as a record whose
  program is gone. The user can still save it to the file, through the
  same conflict check, or discard it. Nobody is told about such a save,
  because the program is gone. A terminal MUST NOT discard a draft
  because its program ended.
- A `withdraw` ends the round. If the user has a draft, the terminal
  keeps it as with `owner-gone` and does not discard it.

### Edit round state

```json
{ "id": "e_Vq8Lr2mZtYc4Hn0p", "state": "saved",
  "path": "/home/me/src/app/.git/COMMIT_EDITMSG",
  "hash": "5b1f0c…", "bytes": 214,
  "createdAt": "2026-12-06T15:03:41Z", "closedAt": "2026-12-06T15:05:02Z" }
```

`path` is the resolved path the terminal actually edited.

## Errors

The Program Question Protocol's errors, plus:

| `reason` | Code | Meaning |
| --- | --- | --- |
| `not-permitted` | -32007 | The file is not a regular file the user owns or can access. Symlinks are resolved first. |
| `binary` | -32008 | The file is not UTF-8 text without NUL bytes. |
| `conflict` | -32009 | `baseHash` did not match the file at request time. `error.data.hash` carries the current hash. |

An error never contains file content, and it never says anything about
files the user cannot access beyond `not-permitted`. That includes
whether such a file exists.

## Limits

| Item | Minimum the terminal accepts |
| --- | --- |
| File size for `edit.request` | 1 MiB |
| Inline content returned | 1 MiB, or the edit limit if that is smaller |
| Open offers and edit rounds per token | 8 |

`edit.open` has no size limit, because it only offers. What the terminal
can display is up to the terminal.

## Program behavior: the `$EDITOR` shim

Every existing tool works unchanged through a small client set as the
editor:

```sh
export EDITOR="program-edit --wait"     # or a terminal's own, e.g. "bctl edit --wait"
```

The shim:

1. Resolves its file argument to an absolute path. An edit round covers
   exactly one file. Given several files, the shim opens one edit round
   for each and waits for all of them. It accepts `+N` as the initial
   line. A file that does not exist is created empty by the shim, as the
   user would expect from an editor, before it sends the request, because
   the protocol does not create files.
2. If the protocol is available, it sends `edit.request` with
   `bind: process`, its own `pid`, and `wait: true`.
   - `saved` or `cancelled`: exit 0. The calling tool inspects the file,
     as it would after any editor. `git` then sees an unchanged or empty
     message and aborts on its own.
   - `conflict`, `withdrawn`, `expired`: exit 1, so the tool knows the
     edit failed.
3. If the protocol is not available, or the request fails with
   `bad-token` or `unavailable`, it runs the real editor in the terminal:
   `$PROGRAM_EDIT_EDITOR`, otherwise `vi`. The shim MUST NOT run
   `$EDITOR` or `$VISUAL` if either names the shim itself.

Programs that open files for the user on their own initiative, such as an
agent pointing at the failing line, SHOULD use `edit.open` and not
`edit.request`. Requesting an edit is a claim on the user's time, and
showing them something is not.

## Threat model

The Program Question Protocol's threat model applies to the transport,
the token, attribution and presentation. In addition:

- **No new file access.** The terminal accesses files as the terminal's
  user on the program's host. A program with the token already runs as
  that user, so the protocol grants it nothing. What it adds is that the
  *user* sees and changes the file, which is the point.
- **No escalation through links.** Symlinks are resolved on the host and
  the opened handle is checked. Targets owned by another user, and
  non-regular files, are refused.
- **Content stays on its host.** The terminal moves content only between
  the host and the user's editor. A reply carries a hash unless the
  program asked for the content. In client/server terminals, content
  crosses to the interface only as far as the interface that displays
  it.
- **No silent overwrite.** A save that would overwrite a change made
  since the editor read the file requires the user's explicit choice.
- **Disguised paths are visible.** The offer and the editor show the
  resolved path and the host, so a request cannot dress up a sensitive
  file under a harmless title.
- **Offers cannot nag the user.** Offers never take focus, are rate
  limited, and are capped per token. A `key` replaces an offer rather
  than adding one.
- **Displayed text cannot open files.** Unlike OSC 8, there is no
  in-band form. A file link printed by a program remains an OSC 8 link,
  under the terminal's ordinary link policy.

## Relationship to other approaches

**OSC 8 (hyperlinks).** OSC 8 is in-band and unauthenticated, so any
displayed text can make a `file://` link. It carries no line, range,
diff or title, and its host part is often ignored. `edit.open` is the
authenticated, structured form. A terminal can keep supporting both.

**`code --wait` and `VSCODE_IPC_HOOK_CLI`.** The closest precedent.
VS Code's integrated terminal puts a socket in the environment, and the
`code` CLI uses it to open files in the window that owns the terminal,
including on remote hosts. `--wait` ends when the tab closes. This
protocol makes that pattern work in any terminal.

**`emacsclient` and `nvim --remote-wait` (`$NVIM`).** These are editor
servers discovered through a socket. Each is specific to one editor, and
none of them handles drafts that outlive the editor process, or
attribution.

**kitty `edit-in-kitty`.** This edits a remote file in the local kitty by
sending its content over the terminal connection. It works well across
`ssh`, but the content leaves the host. Here, a remote host with a
session server edits in place, and a host without one falls back to the
real `$EDITOR`.

**iTerm2 semantic history and WezTerm hyperlink rules.** These recognize
paths in screen text with patterns, so they are heuristic and
unauthenticated. With this protocol the program says exactly what it
means.

## Decisions (rev 0.1)

These are in addition to the Program Question Protocol's decisions:

1. **Shared transport and `hello`** with the Program Question Protocol.
2. **Offers only.** No request opens an editor or viewer on its own,
   not even one from the terminal the user is typing in.
3. **Git revisions are allowed** as the other side of a diff, when the
   terminal lists `git` in `diffAgainst`.
4. **One file per request.** Programs that need several files send
   several requests, and the shim does this for them.
5. **No file creation in 0.1.** The file must exist. The shim creates an
   empty file itself when asked to edit one that does not.

## Revision history

| Date | Revision | Changes |
| --- | --- | --- |
| 2026-12-06 | 0.1 | First draft. Review decisions recorded: shared `hello`, offers only, Git diffs, one file, no creation. |

## Appendix A: BeagleTerm reference implementation

Informative. `edit.open`, `edit.request`, `edit.wait`, `edit.withdraw`, `edit.list`, and `bctl edit` are implemented. BeagleTerm has no setting that sets `EDITOR` or `VISUAL`; set `EDITOR="bctl edit --wait"` yourself.

| Protocol | Related primitives | Program Edit |
| --- | --- | --- |
| Endpoint, token | — | The same per-daemon listener (see the Program Question Protocol's appendix) also serves `edit.*`, and the shared `hello` lists both protocols. |
| File access | The daemon's `file.*` operations run on the program's host. Whole-file reads and writes are capped at 50 MiB; ranged `file.serve` reads return up to 8 MiB per request with no limit on the file's total size. `FileRpcHandler.ResolveRemotePath` is not containment (AGENTS.md, security item 1). | `edit.*` resolves through a checked open in the `GitRpcHandler.ResolveContainedChild` + `EnsureHandleRemainsContained` shape: resolve the path, open the file and verify that it is a regular file. On Unix, the daemon also verifies that the file belongs to its user. On Windows, it relies on the user's file access rights. The editor sends `expectedVersion` with a conditional write. The daemon checks the current file version and verifies it again before replacing the file. |
| Offer | `bctl editor open` / `viewer open` and `ui {domain:"editor"}` open an overlay beside the caller at once. | `edit.open` and `edit.request` are posts with a marker on the owner's terminal. Clicking the marker opens the post column. From the post, the user can open the editor, viewer or diff. The `bctl editor` verbs stay for agents that drive an editor the user already has open. |
| Drafts | The `editor` desktop attachment carries the unsaved draft in its payload, and a reload hands back unsaved edits. | Unchanged. The attachment also records the edit round id, so a restored editor still answers its round. If the round is `owner-gone`, the editor shows a "program ended" notice and keeps Save and Discard. |
| Outcome | — | Closing the overlay ends the round. `saved`/`cancelled`/`conflict` go through the same `Settled`/waiter path as `question.wait`. |
| Shim | — | `bctl edit --wait` implements [the shim](#program-behavior-the-editor-shim). Set `EDITOR` or `VISUAL` yourself. Set `PROGRAM_EDIT_EDITOR` to choose a fallback editor; otherwise the shim uses `vi`. |
| Remote | A WSL/SSH workspace's daemon owns its files. | Nothing extra. The daemon on that host is the program's host, and content crosses the bridge only to the editor that displays it. |
