---
paths:
  - "src/BeagleTerm.SessionServer/Posts/**"
  - "src/BeagleTerm.SessionServer/Surfaces/**"
  - "src/BeagleTerm.SessionServer/Mailbox*.cs"
  - "src/BeagleTerm.SessionServer/ProcessMailboxes.cs"
  - "src/BeagleTerm.SessionServer/ConversationFollow.cs"
  - "src/BeagleTerm.Frontend/src/lib/components/posts/**"
  - "src/BeagleTerm.Frontend/src/lib/components/NoticeFrame.svelte"
  - "src/BeagleTerm.Frontend/src/lib/utils/notice-placement.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/post-placement.ts"
---

# Posts, answers and mailboxes

**Everything posted to the user is one record, a post, and it is the daemon's** (`PostStore`,
`posts.db`, `post.*`; SPEC §6.5). A notice and a question are the same `Post` with optional parts —
`question` (options, recommended, multiple, freeText), `surface` (a surface its emitter waited on:
`surface_ask`, a form, an interview round), `answer`, `state` (`open` / `answered` / `dismissed` /
`withdrawn`), `thread`. An agent posts with `bctl notice post` / `notice_post`; its token proves who
it is and the post records it; the project defaults to the caller's. `key` replaces, `category` and the
reserved `routing` are for routing. The window never runs a `command:` effect — it only opens
`open-file:` in the viewer — and only a window may read, dismiss, press or answer. An unread `action`
post is an Inbox "Needs you" row and raises attention.

Every answer travels ONE path, `AnswerDelivery`: a notice button, a question's choice, a surface action,
an interview round and the user's dismissal are each queued as a surface event under the post's thread
(what `surface.waitEvent` returns, so `surface_ask` and `notice wait` read the same thing) and recorded on
the open post in that thread; a reply to a plain question (`PostAsks.IsReplyable`) goes to the poster's
mailbox instead. A post that only informed is deleted on dismiss; one that asked is closed and kept as the
record (what the review archive was). `notice.*` and `surface.archiveList/Get` are the same handlers seen
the old way — `notice.list` shows only posts that are not a surface's and are in the queue — so an older
window degrades to what it knew. A newer window on an older daemon gets `unsupported` for `post:list` and
falls back to `notice:list`. `posts.db` imports `notices.db` and `reviews.db` once (read-only, one
transaction, verified, then a marker): a failed import leaves the old files live and is retried next start.
Non-asking surfaces (pins, progress, widgets, plain tables) stay in `SurfaceStore`, in memory.

**The text of a saved page is not in memory.** A post knows its page's hash and size (`SavedPage`, `PostSurface.PageBytes`);
`HtmlOf`, `DataWithPage` and `PageOf` read the text from `posts.db`, outside the store's lock. `Post.Html` is null for a notice whose
page is over 1 MB: ask `HasHtml`. A page that is not in the file yet stays on its post (`PostStore.InFile`). Model: `page-read`.

**An answer is on disk before anyone is woken, and is given again until it is acknowledged.**
`AnswerDelivery.Deliver` commits the act and the answered post in one transaction
(`PostStore.SaveAnswer`, table `unheard_answers` in `posts.db`), then queues it, then wakes the waiter;
if that commit fails the user is refused (`not-saved`) and nothing is recorded. A client that sends `ack`
on `surface.waitEvent` gets an act again until it names its id there or in `surface.ack`; one that does
not (an older bctl) is taken to have it once the reply was written, and gets it again if that write
failed. The disk decides what is still unheard, which is what makes a crash and a live upgrade safe: never
answer "is it heard?" from memory. Add no table column by raising `user_version`: an older daemon then
runs in memory. Upload parts of an interview stay in memory, and a form field declared masked is written
as null (`MaskedValues`). In `tools/bctl`, read events only through `waitSurfaceEvents`, and acknowledge
after the act is handled.

**A mailbox message is on disk before its sender hears "delivered"** (`MailboxStore`, the additive `inbox` table in
`posts.db`; `ProcessMailboxes` is the view over it). What cannot be saved is refused (`not-saved`), never kept in
memory only. Rows are keyed by process id, never by pane number. Reading offers; only an ack (or, for an older
reader, the written reply) removes. "No such process" drops mail only for a process this daemon had: mail read back
from disk is held until its process arrives. Never bump `user_version` for a new table here: an older daemon would
refuse the whole file.

**What waits for an agent follows its conversation, not its process** (`ConversationFollow`, the additive
`agent_conversations` table; `docs/features/process-messaging.md`, "An agent that is closed and resumed"). Mail, unheard
answers and open questions of an ended agent go to the process that resumes its conversation. The only proof of a
conversation is the daemon's own record (`ProgramResumeStore.Save` is the one funnel): never link two processes by
anything a client says, `continueOf` included. One process holds a conversation; a second one gets nothing until it ends.
Nothing moves before `Settled` (a terminal may still arrive from another daemon) or after `Freeze`. "Its process is gone"
is no longer a reason to close a question or drop mail: ask `AwaitsResume` first. What a process had before (`past_conversations`) is for the
list of open panels' conversations alone (`ConversationList`, `docs/features/conversations.md`): nothing follows it. An answer being saved asks whose the
question is under `SurfaceStore`'s unheard gate, the same gate the hand-over takes.

**A backlog plan's questions are a round, and BeagleTerm is who asks** (`BacklogPlanQuestions`, `PostRound.BindItem`; statewalk model
`plan-round`). It has no process, so it is answered with no terminal alive (`PostRpcHandler.AnswerItemRound`). The item is right, the round follows: never
decide from the post whether a plan is answered, and give the project page no form or answer store of its own. `Post.Work` names the item
also on an agent's own posts; a plan's round is the one without `from.processId`.

**A post never renders among the terminals.** Mixing questions in with agent tiles confused which
terminal had asked, so a post (question or update) lives only in the post column (the desktop's notice
column), the Inbox and the rail. A terminal, chat or dock card shows only a marker ("Asks you
something", with a count) for the posts it OWNS (`from.processId`), and a click opens the column at
that post, focused. Nothing opens or takes focus on its own. The decision is one pure function,
`post-placement.ts`, over facts the daemon supplies (a post's owner, a surface's `review` mark, whether
the host keeps posts). A surface that asks (an interview, or one its emitter waits on) is routed to the
column whatever `placement` it asked for, including `panel` and `overlay`, and the interview popup and the
Inbox's open-review act redirect there. Surfaces that ask nothing keep their placement. A host from before
posts has no post to open, so its questions keep the old placement. Every card names the agent, project
and host, links to the owner, and answers go to that owner, never to the focused terminal.

**The post column sits beside the tiles or above them, decided from the area the two share** (`NoticeFrame`,
`notice-placement.ts`). Beside (right) when the tiles keep 560px next to a column of the default 460 and the area
is not taller than wide; also when it is under 520 high and at least 640 wide (too short to stack); otherwise above, at
full width. Each boundary has a 32px margin in favour of where the column is. The area is what the rail, file tree, ports
drawer and dock leave; never feed the column's own or chosen size into the rule, it would change its own input. The
move is the frame's `flex-direction` and nothing else: the same elements in the same order, so a half-typed answer, focus and the
terminals stay. Never render the column in two branches. While the handle is dragged it does not move, and the drag's end
decides again (model: `question-panel-placement`). Above, it fits its content up to 45% of the area (never capped below
260px), or takes the height the user chose, up to 70% (`noticeColumn.height`, apart from `noticeColumn.width`).
