---
paths:
  - "src/BeagleTerm.SessionServer/Activity*.cs"
  - "src/BeagleTerm.SessionServer/AgentWork.cs"
  - "src/BeagleTerm.SessionServer/ProgramStatus.cs"
  - "src/BeagleTerm.SessionServer/TerminalNaming.cs"
  - "src/BeagleTerm.Frontend/src/lib/utils/activity-state.ts"
  - "src/BeagleTerm.Frontend/src/lib/components/StateRing.svelte"
  - "src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts"
---

# Activity state

**Activity state is one vocabulary, shared.** Every long-running surface answers the same five
questions about itself — connected, working, gone quiet, stuck waiting on me, idle — and each one
used to answer them differently: three agent chats with their own status strings, widget panels
with a separate stale/frozen notion. `lib/utils/activity-state.ts` owns the vocabulary
(`disconnected` / `needs-input` / `stalled` / `working` / `ready`) and the one function that
decides it; `lib/components/StateRing.svelte` renders it as a ring; `lib/stores/attention.svelte.ts`
escalates it to the desktop tab and the OS. The states are about the USER's decision ("must I do
something?"), not about protocol internals, which is why one set covers agents, widgets and
transports alike.

Priority within `resolveActivityState` is load-bearing: `disconnected` outranks everything, and
blocked-on-user outranks busy — a turn is still technically open while a permission prompt is up,
and reporting that as "working" is what let prompts sit unanswered behind a spinner. `stalled` is
measured from the last OUTPUT, never from when the request began (deadlines are on silence).

**For a terminal, `stalled` is the daemon's word, never a window's timer** (`ActivityQuiet`,
`process.activity {quiet: {since, why}}`). The window used to time `lastOutputAt`, but that value is as of
the last frame, and frames are sent on change, so a Claude whose spinner never stopped read "no output for
a while" 20 s after it said "working". Silence is the last thing asked. A working terminal is never quiet
while its agent's hooks say a tool call or subagent runs (`AgentWork`: `PreToolUse` … `PostToolUse` /
`PostToolUseFailure` by `tool_use_id`, `SubagentStart` … `SubagentStop`), a hook was heard recently, it
is suspended, its turn rests on background work, or a process under it uses CPU (the shared `/proc`
snapshot). Only then is it quiet, and it says what it checked. A command block's own silence is never a
stall. Only an agent chat, whose session lives in the page, still times itself.
`demandsAttention` takes `idleAwaitsUser` rather than assuming: an idle AGENT is waiting for your
next prompt, an idle widget panel is just a panel.

**A turn paused on its own background work is `working`, never finished.** An agent whose turn has
ended while its background agents, shells or monitors still run will be woken by each of them, so
nothing is owed by the user. The daemon decides it in one place (`ActivityClassifier.HoldForBackground`):
an idle verdict with work behind it becomes `working` with `phase: "background"` and evidence
"waiting on 2 subagents, 1 shell", which the Inbox lists under Working as "working in background" with
the calm orb, the rail never calls stalled (silence is expected), and no turn outcome is recorded
until the work ends (plus `BackgroundEndGrace`, the moment before the wake). It is a phase of
`working`, not a sixth state, because the vocabulary answers "must I act?" and the answer is the same
no. The work comes from the agent's own word first: the beagleterm plugin's Stop / SubagentStop
hooks run `bctl activity hook`, which relays Claude Code's `background_tasks` to
`process.reportActivity {background}` (token-checked: only the terminal itself may say it); a new turn
retires the report. The footer is the fallback, and its wording changes (`7 shells · ← 2 agents`
became `9 background tasks`, which matched nothing and read as finished). The process tree was rejected: Claude's
subagents run in-process and leave nothing there, and Toolhelp on Windows has no command lines. A
dev server left running keeps its row in Working, saying so — the price of never calling a paused
turn finished.

**A program's own word is OSC 7501, and its precedence is written once.** The daemon implements the
Program Status Protocol (`ProgramStatus.cs`, docs/features/program-status.md): a per-terminal record
set, kept in the session server, that is dropped on exit, at `OSC 133;A` and on RIS. `blocked` maps to
needs-input, `working` to working, and `idle`/`done`/`error` to idle. `OSC 9;4` and `OSC 1337;BeagleState=` /
`BeagleStatus=` are aliases that produce the same records. `ProgramStatusActivity` is the ONE place
that ranks records, an RPC report and the screen classifier. Never add a second place to read a
program's self-report; add an alias that maps onto the records instead.

**One word outlasts its turn, and it is not the activity state.** A terminal's own `needs-input` report, or a program's `blocked`, is
also kept as a prompt hold (`PromptHold`) until the user's own next prompt, through Stop and a live upgrade. Only what would end the
terminal reads it (`BacklogCloseRule`); the verdict above never does. Input that is not the user's (`WriteInput` with neither
`fromUser` nor `fromDevice`) must not end it, nor may an
agent's later `working` or `idle`: hooks report those in the same way. The agent's word and a program's are kept apart; the program's ends with its record.

**A record must not outlive its work.** Programs do not always close what they open: Claude Code
opens an OSC 7501 child record per background shell and subagent and never clears one, and a Claude
terminal showed "working" for days on ten long-finished shells. The record set therefore has guards
the spec does not require (docs/features/program-status.md, "Stale-state guards"): the agent under a
shell quitting drops its transient records; the Stop hook's `background_tasks`, now relayed with
ids, closes the agent's records of tasks that ended (`ProgramStatusSet.CloseEndedTasks`); and a
`working` record nobody renewed for 12h expires (`ExpireStaleWorking`; `blocked` never does). And
once the Stop hook has ended a turn with background work reported, the agent's own `working` is read
as that background (`phase: background`), not as a busy turn: it was what let a reply sit unsent
behind a spinner. A mailbox ping the agent titled itself from is never a terminal's name
(`MailboxPing.IsPingTitle`, `TerminalNaming.CleanTitle`); the name keeps the title from before it.

**A model may guess a terminal's state, but never decides it.** The optional state summarizer
(`StateSummary/`, docs/features/state-summarizer.md) asks a cheap model (`claude -p --model
claude-haiku-5-5`, the user's own CLI; a held `ANTHROPIC_API_KEY` is its credential, `--bare`) to read a
redacted screen when a terminal's own word is missing or stale, after the screen changed and went quiet,
rate-limited per terminal and per hour. The guess rides beside the verdict as `inferred` and is never
the verdict: it is sent only while nothing the program said is newer, and attention, the Inbox and
auto-continue never read it. No CLI on the host, or `BEAGLE_STATE_SUMMARIZER=off`, and it is off. Test
servers never enable it (`EnableStateSummarizer` is production-only, like the spare host).

Attention clears when the user LOOKS, not when they answer — activating the tab, or refocusing the
window onto an already-active desktop. Nothing is raised at all when the desktop is the open tab
and the window has focus: flashing what someone is staring at is how an indicator gets trained out
of a user's attention, and it could never clear, since clearing is keyed on activating a tab that
is already active.
