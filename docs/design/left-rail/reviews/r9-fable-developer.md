SCORE: 8/10

## 1. Verdict

v9 answers sol's three round-8 must-fixes correctly, and every source claim I was asked to check holds in the code. The `hydrate` / `report` split, the pipes `seq` path and the Copilot `NoteFailure` rule are all implementable as written. The score drops from 9 because the new single-open-turn admission makes the daemon refuse a `/claude` prompt that it accepts today, on a path the chat shell reaches by design (a Stop the CLI does not confirm within 5s), and the chat shows nothing when that happens. That is rail bookkeeping gating the user's input, and it is one rule change to fix.

Read this round: `CHANGES-v9.md`, SPEC v9 §3.7 in full, §13, the B11/B8 lines of §8/§11/§3.8, and the scored part of `r8-sol-developer.md`. Source read is listed under each finding. Not re-read: §§2–7, the mockup, the PNGs.

## 2. MUST-FIX to reach 9/10

1. **Do not refuse a `/claude` turn start while a turn is open. Merge it, as Copilot does. — §3.7 ("One open turn, for every agent"; the wire-path table, daemon row; the case table "the input is refused"), B11, §9.3, §13 Q2**

   What the code does today:
   - `AiChat.svelte:272–312`: Stop waits `STOP_CONFIRM_MS` (5s) for the agent's own end of turn. With none, `settleStopped` calls `session.settleTurnLocally(...)`, tells the user "It may still be finishing that turn on its host", and the composer is enabled again. `ai-chat.svelte.ts:156–163` documents the next step: "A new turn starts (the user sent a prompt): late output of an abandoned one is now live".
   - `ClaudeChat.svelte:1076` then writes the prompt to the CLI's stdin, and `ProcessRpcHandler.HandleProcessInput` (709–760) writes it unconditionally. The CLI takes it when it gets there.

   What v9 does on the same path: the daemon's turn is still open (no `result` has arrived), so `Begin` refuses and the write never happens. The spec says "the composer is already disabled while a turn runs", which is true only while the page's `isProcessing` and the daemon's open turn agree. A locally settled turn is exactly where they do not.

   The refusal is also invisible. The spec says "The chat shows the refusal as it does today". Today it shows nothing: `sendInput` carries no correlation id (`process.svelte.ts:482–490`), `ClaudeChat`'s three `process:error` handlers cover spawn (1024, returns when `processId` is set) and attach (394, 973), and the store's handler (`process.svelte.ts:653–668`) acts only on `held-elsewhere`. So the user's message is appended, `AiChat.svelte:351` raises the spinner, and nothing answers until the abandoned turn's result arrives, if it ever does.

   **Change:** admit the write always. A `turnStart` that finds a turn open begins nothing and announces nothing, the same rule the spec already states for Copilot ("`true` written over `true` begins nothing"). The next `result` ends the open turn. If the CLI answers the second message with its own `result`, that line finds no open turn and is ignored, which the assembler already specifies. The cost is that the second message's work can be reported finished one result early. That is a tracking inaccuracy, and it is the right side to err on: nothing the rail counts may stop a prompt reaching the agent. ACP's existing refusal (`AcpService.cs:456`) stays as it is; it is the product's behaviour today, not something B11 adds.

   **Acceptance:** Stop, no result within 5s, local settle, send a second prompt: the bytes reach the CLI's stdin; one result gives one ending for the open ordinal; a second result changes nothing; no ordinal is skipped or reused. Delete the "a turn is open" arm of the "input is refused" case and the matching sentence in §13 Q2.

## 3. Should-fix

1. **Say that the `*.created` synthesized by an attach does not hydrate. — §3.7, "A chat this page creates is hydrated with zeros when it binds"; §9.3**
   The wording is right, but the bind is one function for both cases: `AcpChat.svelte:323–361` handles `acp:created` for a create and for a reattach, told apart only by `attachSessionId` (361). An attach sends its synthesized created first, then the journal replay, then `acp.attached`. A zero baseline set at that created turns every replayed `turnBegan` and idle into a live event above it, which is sol's round-8 finding again by another door. State it: zeros only when the chat has no attach target; an attach hydrates only from `*.attached`. Add the test: attach to `{4, 4}` with journalled `turnBegan`/idle records and no mark files nothing.

2. **The per-key queue before hydrate is one merged record, and it needs a bound. — §3.7, `agentTurns`**
   Every message carries the whole state and the merge is a max, so "queued, in arrival order" buys nothing over one max-merged pending state per key (the `outputSeq` of the newest completion kept beside it). A key that is never hydrated (a chat closed mid-attach, a failed attach with no retry) must not hold it forever: drop it on `forget`, and cap the number of unhydrated keys the way `early-execution-events.ts` and `earlyOutput` (`process.svelte.ts:162–175`) cap theirs.

3. **Make `Begin` + `WriteInput` one critical section that snapshots also take. — §3.7 wire-path table, daemon row**
   "A throw rolls the begin back under the same lock" leaves a window in which an attach or list reply reports `{n, n−1}`. After the rollback no message corrects a page that hydrated from it, and it shows a turn running with no end coming. `WriteInput` is synchronous (`ProcessRpcHandler.cs:739`), so hold the state lock across both, or begin only after the write returns.

4. **Copilot: a delta after idle begins a turn nothing ends. — §3.7 agent table, Copilot row**
   `CopilotRpcHandler.cs:866` raises the flag on any delta. Today a stray late delta costs a wrong `busy` on the next attach. With ordinals it begins turn n+1, writes a working mark, and stays Working until some later idle. Either do not count the delta site as a beginning (only the two send sites), or accept it and list it under "not verified" beside the SDK's ordering.

5. **`SessionErrorEvent` with no idle after it. — §3.7, Copilot row; CHANGES §9**
   `NoteFailure` followed by `End` is correct when idle follows (`CopilotRpcHandler.cs:921, 931–943`). That it always does is the SDK's contract and is unverified. Say what the row shows if it does not: still Working, as today's spinner would be. No new mechanism is needed.

6. **State the bound in the task turn encoding. — §3.7 thread table, task row**
   `workerGen · 2²⁰ + workerTurn` is sound, and B8 keeps one rule. Add the assertion that `workerTurn < 2²⁰` and a test at the boundary, so an overflow fails loudly and does not read as the next generation.

## 4. What is already strong

Verified in source this round:

- **Hydrate vs report, reconcile.** The three-order race argument (§3.7, last bullet of the reconcile table) is right, because both writers check the row's `ret` for the named turn. The only reconcile path to a return is a working mark at turn n with `completedOrdinal ≥ n`.
- **`turnBegan` in place of the correlated reply.** `AcpRpcHandler.cs:384–392` replies `{ok:true}` without awaiting the turn, and Copilot failures go to `copilot:error`, so the deleted reply path had exactly the channel problem sol named. A notification removes it.
- **The pipes seq, hop by hop.** `PtyOutputPump.Append` is `void` and takes `_lock` (460–477). `OutputNotificationFrame` writes a fixed prefix ending at `"data":` and the static suffix `"}}\n` (31–53). `MessageSender.BuildObjectFrame` writes every property of the daemon's params (87–104), and the slow path round-trips the raw text (`BridgeNotificationRouter.cs:261–274`), so the GUI needs no change. I found no coalescing of `process:output` in the GUI or the page store that would merge two frames' sequences. `process.svelte.ts:615–643` passes bytes only today; `earlyOutput` is replayed in order on subscribe (545–549), so keeping `seq` there works.
- **`whenRendered`.** `ClaudeChat.svelte:714–727` parses synchronously inside `flushSync` in the output callback, which settles CHANGES §9's doubt. The page parser also delivers a complete object before its newline arrives (`claude-pty.ts:165–172`), so the page can only be ahead of `outputSeq`, never behind it. The 2s bound and the three immediate "unwatched" cases are right.
- **ACP and Copilot ordering.** `AcpConnection.cs:345` invokes the notification handler synchronously on the read loop, and the response that resolves `session/prompt` is read after (367). `SendGated` (`AgentSurface.cs:119–133`) queues under one lock with a single drainer (160–188), and `Send` appends to one chain per session under `_sendChainLock` (89–107). `acp.delta` and `acp.idle` both go through it (`AcpRpcHandler.cs:79–84`), as does all of Copilot (`SendToOwner`, 962–963).
- **ACP has no error-then-end path.** `AcpService.cs:462–490`: the flag clears at 484, then `ReportFailure` (488), then `SessionIdle` (489). `ReportFailure`'s only other caller is 407.
- **My round-8 notes.** All four are taken: the task row's incarnation is the task id (596, 750, 909); the assembler strips one `\r`, runs after `Append` outside the lock, pipes only (633–636); overflow sets `unknown` and the next `turnStart` begins clean (639). `railGraph.sync([])` I took from CHANGES §5 and did not re-read in §2.5.
- **Rekey idempotence** (destination wins untouched, repeat is a no-op) is the right answer to sol's should-fix 1.

## 5. Answers to open questions

1. `USER_PRESENT_MS` and the 60s window: keep both internal and clock-injected; tune from real use before exposing either.
2. B11 for `/claude`: the design does not depend on the result's field names; leave the outcome unset when neither is recognised, as specified. The second half of the answer changes with must-fix 1: merge a second turn start, do not refuse it.
3. One `sm:reconnect` then the stragglers: keep it, decided by the two-desktops-one-host test in 1d.
4. CHANGES §4, the deviation: keep the notification for every turn. It is smaller than the reply path and removes a race; I would not reverse it.

Review file: `C:\Users\dev\work\beagle-term\test-results\sidebar-design\reviews\r9-fable-developer.md`. No repository source was edited; nothing was built or run.
