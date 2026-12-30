---
name: beagleterm-catch-up
description: Get the user back into an old thread of work in BeagleTerm in fifteen seconds, or clear it out - check against live origin and GitHub whether the branch, PR or backlog item is still needed, then either DROP it (close our PR, tell the teammate, stop what this thread started by recorded handle, release its leases, withdraw its stale notices) or CONTINUE it (rebase with --force-with-lease after checking the base for conceptual conflicts, focused checks through fleet-run or tman) and post the state as one notice whose title is the next decision; a whole project's stale worktrees become one interview round, one card per thread. Use when the user says "catch up", "catch me up", "where was this", "is this still needed", returns to a terminal or worktree that has sat for days, or asks to triage or clean out old branches, worktrees or finished backlog items.
---

# Catch up

Adapted from the `catch-up` skill in t3dotgg/tstack (MIT). The user left this work days ago. Get
them back into flow with minimal reading, or clear it out if it is no longer needed. The answer
goes to the window (a notice or an interview round), not only to your terminal: they may be
reading on their phone.

"Catch up" authorizes: closing this thread's own PRs and the issues it opened, one handoff comment
on a teammate's PR, rebasing and pushing with `--force-with-lease`, stopping what this thread
started, and withdrawing this thread's own notices. It never authorizes merging, closing a
teammate's PR, or touching another live agent's checkout.

## 0. Scope: one thread or a sweep

- **This thread:** the branch and worktree of your working directory, its PR, its backlog item.
- **A sweep** ("catch me up on the project", "clean out old branches"): every worktree from
  `git worktree list`, plus local branches with an open PR of ours, plus finished or failed backlog
  items (`bctl backlog list --all`). One that "ended without closing" waits for somebody to say how it ended: check its work, then
  `bctl backlog done ID`, or `--given-up`, or reopen it. Triage each with step 1. For more than ~5, fan out one
  sub-agent per thread for step 1 only; you do the decisions and the actions.

Before touching any checkout, see who is in it: `process_list {all_hosts: true}`. If a live agent's
cwd is that worktree, do not rebase or clean it: `message_send` the agent and ask, or skip it and
say so.

## 1. Is the work still needed?

`git fetch origin`, then check live GitHub (`gh pr view`, `gh pr list --search`) and the current
default branch:

- Was our PR merged or closed already?
- Does the problem still exist on the default branch, or was it fixed, removed or made obsolete by
  newer architecture?
- Is a teammate, or another agent in BeagleTerm, further along (a merged fix, or an open PR that
  goes further)? Search PRs and issues for the same symptom, not only the same branch.
- Is it still worth the user's attention?

Choose **DROP** only when the evidence is clear. A borderline call is **CONTINUE**.

## 2A. DROP: close, notify, clean up, settle

1. **Close** this thread's open PRs and the obsolete issues it opened, each with a one-line reason
   and a link to what replaced it. Closing in favour of a teammate's *open* PR leaves the shared
   issue open for their PR to close.
2. **Notify:** in favour of a teammate's open PR, comment there once: ours (link) is closed in
   favour of theirs; please tell the user directly if theirs will not merge.
3. **Clean up by recorded handle only** - never by port, process name or pattern:
   - operations it started: `bctl op cancel <id>` (`operation_cancel`);
   - fleet leases and reservations: `fleet_release`, `fleet_unreserve`;
   - a queued backlog item for the same work: `backlog_remove`;
   - a pid: kill it only after `provenance_of` names this thread's terminal or project;
   - its worktree: `git worktree remove <path>` without `--force`, only when clean and its branch
     is merged or closed. Delete the local branch with `git branch -d`, not `-D`.
   Leave shared data, uncommitted user edits and anything without a handle; list them in the receipt.
4. **Settle:** withdraw this thread's own stale notices (`bctl notice withdraw --key <key>`),
   close its status (`bctl activity status done --msg "Caught up"`), then post one receipt:

       notice_post {kind: "update", key: "catch-up", title: "Dropped: <thing>",
         summary: "Superseded by #412 (merged).", body: "Closed #398. Left: build/ (untracked)."}

   If any close, comment or cleanup failed, post a kind `action` notice naming the blocker instead
   and stop: an unsettled thread must not look settled.

## 2B. CONTINUE: modernize, then one question

1. **Modernize**
   - Read what changed on the base since the branch diverged (`git log --stat <merge-base>..origin/main`
     on the touched paths) for conceptual conflicts: changed APIs, invariants, moved or deleted
     files. A clean rebase does not prove the implementation still fits.
   - If the goal holds but the implementation no longer fits, do not push: note the smallest
     credible rewrite, and offer to queue it (`backlog_add` with that note as the prompt).
   - Otherwise rebase onto the fresh base. Use a fresh worktree when this one has uncommitted
     user edits. Confirm intent with `git range-diff`, run focused checks for the touched area through
     `fleet-run` or `tman` (never a raw suite on the hub; read failures with `checks_get`), and push
     with `git push --force-with-lease=<branch>:<pre-rebase-sha>`.
   - With no PR yet, rebase a clean local branch; leave a dirty one alone and say so.
2. **Tell it as one question.** The update is the question (beagleterm-notices): the title is the
   next step as a decision, the summary is what this is and why it still matters, the body is at
   most five lines. No commit logs, no diff play-by-play.

       notice_post {kind: "action", key: "catch-up",
         title: "Re-request review on the cache-eviction fix?",
         summary: "Stale entries still survive a restart on main; #398 fixes it.",
         body: "- Where: #398, rebased on main, CI green, 1 unresolved review thread\n- Left: answer the TTL question in that thread",
         question: {options: [
           {id: "review", label: "Re-request review", detail: "I answer the thread and ping the reviewer"},
           {id: "queue", label: "Queue it", detail: "A backlog agent finishes it when there is room"},
           {id: "drop", label: "Drop it", detail: "Close #398 and clean up"}],
           recommended: "review"}, wait_seconds: 600}

   Then act on the answer. If the user is away, the question stays in the Inbox: say in your terminal
   that you are waiting, and leave your status as needs-input.

## A sweep: one round, one card per thread

Do the DROPs whose evidence is clear without asking: they are authorized. Put everything else in one
`interview_ask`, one card per thread, the recommendation first with a one-line why:

    interview_ask {title: "Catch up: beagle-term", intro: "14 worktrees: 9 dropped (merged or superseded), 5 need you.",
      questions: [
        {id: "fix-ring", kind: "choice", title: "fix/ring-spins: rebase and re-request review?",
         options: [{id: "continue", label: "Continue"}, {id: "queue", label: "Queue for an agent"}, {id: "drop", label: "Drop"}],
         recommended: "continue", why: "Still reproduces on main; the rebase was clean and CI is green."}]}

Post the full table (thread, verdict, PR, CI, what was cleaned) as a surface (`surface_post`, a
table) and link it from the intro. Then carry out each answer and post one `catch-up` receipt.

## Never

- Merge anything, or close or push to a teammate's PR.
- Kill by port, name or pattern, or `git worktree remove --force` / `git branch -D` on a catch-up.
- Rebase a checkout a live agent is working in.
- Leave a "working" status or a stale question up after you settle.
