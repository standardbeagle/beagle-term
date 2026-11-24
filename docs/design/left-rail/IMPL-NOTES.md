# Implementation notes (from round-11 reviews of SPEC v11)

Binding for the build. Each item is something the spec leaves open or slightly wrong.

## From Fable developer r11 (9/10)

1. **Splitter must not read its own cells reactively** (§2.5). Keep last projections in a plain
   non-reactive `Map` (or `untrack`) and compare against that; put the comparison in `rail-cells.ts`
   so vitest covers it (effects don't run under vitest).
2. **Seed cells synchronously** in the `rail-graph` controller constructor before creating effects.
3. **Write threw with a recorded `earlyResult`** (§3.7 /claude table): `Begin(uncertain)` then `End`
   with the early result in the same hold. Clear `earlyResult` on every exit from the commit.
4. **`queuedStart` is a count**, not a boolean. Each result that ends a turn begins the next uncertain
   one while count > 0.
5. **ACP lock order**: state lock → `_gateLock` → `_sendChainLock` (`AgentSurface.cs:89–133`). Never
   take the state lock while holding `_gateLock`; do nothing under the state lock beyond
   record-and-enqueue. Read `Journal.RecordAndResolveOwner` first; if it does I/O inline, have `End`
   return the snapshot and enqueue the idle through a small ordered queue.

Should-fix:
- Track separately: `process.kill/attach/transcript/resize` and `sm.stop {processId}` share the
  `process:<id>` chain with the synchronous `WriteInput`, so closing a `/claude` chat hangs behind a
  blocked stdin write. Pre-existing.
- `updateProcess`: 12 occurrences incl. definition, not 15 callers.
- `structure` splitter reads desktops, session managers AND connection states; count it in the budget test.
- One owner deletes cells: the splitter.

## From sol r11 (dev 8, UX 9)

6. **Uncertainty latches** (supersedes "certainty returns" in §3.7). Once a `/claude` process has had an
   overlapped prompt, every later turn in that process incarnation is `uncertain` until the process
   restarts (new incarnation) — not merely until the synthetic ordinal closes. Every prompt still
   reaches stdin. Acceptance: A/B/C then D, with a reload between results; no newer work ever becomes
   an ordinary finished return.
7. **Enqueue-only under the state lock, for real.** `AgentSurface.SendGated` → `Drain` → `Send` →
   `ServerClient.WriteCoreAsync` can write synchronously (`AgentSurface.cs:99–185`,
   `SessionServer.cs:1839–1863`). Under the state lock only append an immutable captured notification
   to an ordered queue; serialization, journal callbacks and transport writes drain outside. Applies to
   ACP's idle and to `process.turn`. Acceptance: a controllable sink asserts no invocation while the
   producer holds the lock — first notification, and one after a completed chain link — with
   version-order asserts.
8. **`uncertain` is part of the durable return.** `ThreadRow.ret` (and `past`) carry `uncertain`;
   preserved through filing, hydration, reconcile, settle/undo. A saved uncertain return stays
   "may have finished" with Open when its host is unavailable. Replace B11's "overflow sets
   `unknown`" wording with `uncertain`. Acceptance: persist an uncertain return, reload with the host
   down, settle and un-settle.
