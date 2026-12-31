---
paths:
  - "src/BeagleTerm.SessionServer/Transcript*.cs"
  - "src/BeagleTerm.SessionServer/AgentSessionJournal*.cs"
---

# Transcripts

**What a restart keeps is the record, never the process.** The daemon mirrors three things into
`TranscriptStore` (`<data dir>/transcripts/<kind>/<sha256(key)>.jsonl`, on the host that owns the
session — a remote session's history belongs to the remote host, the same reasoning as the
PSReadLine history file): the console timeline behind `sm.getHistory` (kind `console`, keyed by
the session manager's **index key**, because the id is minted per connect and the index key is
what a reconnecting GUI presents — and seeded ONLY when the file's `daemonInstanceId` is a
different daemon's: a manager closed or swept on this daemon leaves a file stamped with this
daemon's id, and the next connect under that key starts clean as it always did. Remote managers
key by host URI, so without that rule every new session to a host inherited the previous session's
history, error blocks included — which is how four SSH deployment E2E cases failed on a stale
`stderr-msg` block), the ACP journal's notification transcript (kind `acp`, keyed by
session id; kind `copilot` files from the retired Copilot SDK chat are kept and read only by
`copilot.transcript`), and a pipes process's ring (kind `pipes`, keyed by process id —
a `/claude` chat's JSONL; a PTY's ring is a hand-off buffer behind a screen and is not kept). On
the next `sm.connect` under the same key the new `ConsoleProcess` is seeded from the file, open
executions get an Error entry naming the restart, a System entry marks the cut, and the reply to
`sm.getHistory` carries `recovered.throughSeq` so the frontend can badge the executions that ran
before it (`Execution.recovered`). The journals read their files back at daemon start as
exited-and-`recovered` entries: `*.list` reports them, `*.attach` replays them, and the closing
`acp.attached` says `recovered: true` so the chat opens read-only over the
conversation with a standing notice instead of a "lost" toast. `/claude` has no journal, so
restore reopens a proven casualty over `process.transcript` instead. A recovered chat is not swept
by the exited TTL — that window is for a client that missed an exit by minutes — and a live chat
the TTL does sweep becomes a recovered one in place, file untouched, so `*.list` / `*.attach` find it
exactly as after a restart without one (the sweep used to delete the file ten minutes after the
agent exited, so a chat that finished while the GUI was away lost its conversation). It goes when the
user closes it (`acp.close` / `process.transcript {forget}` delete the file; nothing deletes a
legacy `copilot` file). The
user's own end of a session deletes its transcript (`sm.disconnect`: close process / shut down
desktop; `process.kill`), and **the user's own clear deletes the finished output it covers**
(`clear`, `cls`, Ctrl+L, one block's Clear → `sm.clearOutput`): from the history, the live transcript
and its archive, so no reload, reattach, restart or other window (`sm.outputCleared`) brings it back.
Only output goes: the commands stay for recall, and nothing that runs is touched. A daemon too old to
delete is asked for its mark instead, and the window leaves out what a mark covers. Those are the only
deletes. **Nothing deletes a transcript by age or size** — it is core data, and
limits are for incidental data: there is no retention window (the start-up sweep removes only
leftover `*.jsonl.tmp` rewrite files), and the abandonment sweep never deletes a transcript.

**A chat has one record, and every window reads it page by page** (`ChatRecord`, for `/claude` and `/acp` alike). The daemon puts
a stamp (id, time) on each entry as it records it, and the window gets the same one live: in an `/acp` notification as
`params.entry`, in `/claude`'s stream as a line `beagleterm_stamp` in front of what was read then. A prompt or an answer to
Claude is a line of the daemon's own that says both itself. So a reload, a second window, a dropped link, a restart and a live
upgrade show the same messages, order and times. Never give an entry the time it is read at: one from before there were stamps
is named by its place in the record and shows no time. A window opens with the newest page (`page: true` on the attach or
`process.transcript`), about 256 KB that begins with a prompt, and asks for the one in front of it with the cursor it was given
(`chat.history`), archive included; `totals: true` counts what is in front, for the header. The `/acp` replay ring no longer
limits what can be read back. A prompt's sender is answered when it is on file; one the disk refused was still sent, and the
answer says `unsaved`; so it does when the disk has not answered in 5 s (`ChatRecord.SaveLimit`), because a hung disk must not hold up
the chat's Stop. "On file" is what the end of the daemon leaves there. Lines are not fsynced one by one, so the end of the machine may
take the last seconds. Model: `docs/states/chat-record.md`, and `chat-record-window.md` for the panels.

Writes go through one bounded channel and one writer task. **A chat's agent is not read while the queue is full** (`RoomAsync`), so a
slow disk holds it back and no line of a chat is dropped; what the disk itself refused is said by a gap entry in front of the next line
that is written. For everything else a full queue drops append operations and counts them without blocking a PTY read loop. Flush, reset, header, and delete operations
fail explicitly if the queue cannot accept them, and a control that then fails on disk faults its own
`DeleteAsync` and the next `FlushAsync` — a green flush means the controls before it landed. Callers
must preserve retryable state on rejection or failure (`sm.stop`, `process.kill`, `process.transcript
{forget}` await the delete);
a failed transcript read is not evidence that no transcript exists. The LIVE file is bounded
(`BEAGLE_TRANSCRIPT_FILE_BYTES`, 8 MB) because replay and attach read it whole; past that its older
half is MOVED to `<hash>.archive` beside it (appended, never truncated) — archive + live is every
line in order. The move appends and fsyncs the archive before replacing the live file (flushed temp
+ rename), so a crash between the two can duplicate a run of lines in the archive, never lose one;
an archive that cannot be written (disk full) leaves the live file untouched and the append goes in
past the cap. Readers see the live file only, except a chat's pages and `process.transcript {includeArchive: true}`
(and `LoadAsync(…, includeArchive: true)`), which returns archive + live with `archivedChunks`.
Only a line over 4 MB (`MaxLineBytes`, a framing bound) is refused; deletes take the archive too.
File names are hashes of the key, never the key (an index key or a client-supplied id is not a path component). Switch it
off with `BEAGLE_TRANSCRIPT_DIR=off`, or point it elsewhere with a path. An in-process test daemon
(nonzero port) gets a private temp directory removed on dispose — the `SessionStore()` trap, not
repeated. Interruptions now carry `ownerProcessId`, so a docked process's card (`DockCard`) shows
the loss its pane holds: `disconnected` for a restart, `needs-input` for held-elsewhere/unverified.
