# Shared attention: one model of what waits on the user

Status: implemented (this document describes the code as it is after the change that added it).

## The problem

The user works from the desktop window, sometimes from a second window, and from the phone web client. When
something waits on them, every one of those clients shows it: a question card, a consent card, a tab that flashes,
a dock badge, an OS notification, a Web Push notification on the phone. When the user answers on one client, the
others must stop asking at once. A question answered on the phone that still flashes on the desktop teaches the user
to ignore the flash. A consent the desktop allowed that still sits on the phone's lock screen does the same.

Most of the model already existed before this change. Posts were daemon-owned and broadcast, and activity state was
the daemon's. This change closes the gaps that let a client go on showing a settled item. Before designing it, every
store that holds "needs the user" state was inventoried (below). The rule from AGENTS.md is that the core owns
decisions and UIs pass facts, so no parallel registry was added. Each kind of item already has one daemon owner, and
this change makes every one of them answer the same five questions:

1. What is it, and who is it about? (id, kind, owning terminal, project and agent)
2. Is it still open?
3. Who settled it, and on which client?
4. How does every client hear that it changed, including a client that missed a frame?
5. What does a late or duplicate answer get back?

## Inventory: who owns each item

| Item | Daemon owner | How clients hear it | Who may answer |
|---|---|---|---|
| Agent question (`notice_post` with `question`, a reply box, `surface_ask`, a form, an interview round, a Program Question / Edit round) | `PostStore` (`posts.db`), one record per question | `post.changed` / `post.removed`, now revisioned (`PostFeed`) | a window: the desktop, or the phone through the web host (`respond` scope) |
| Status notice, "your action needed" notice | `PostStore` | the same feed | a window (read, dismiss, press) |
| Consent: may another client act on a terminal the window holds (`UserConsent`) | `UserConsent` and its surface (`beagle-consent-*`) | `surface.changed` / `surface.removed` | a local window; the phone only with a fresh WebAuthn assertion (`approve` scope, `/api/consent`) |
| The session server's other questions (overuse, auto-continue) | their services, as `beagle-*` surfaces | `surface.*` | the local window only |
| A terminal waiting on input, an agent idle and waiting for its next prompt, a turn that ended | the activity classifier (`process.activity`, the `resolveActivityState` vocabulary) and the kept turn outcome (`InboxRule`) | `process:activity` to every window client (`ActivityPublisher`), not only the terminal's holder | nothing is "answered": typing, a prompt from any client, or the agent starting work ends it |
| Agent permission prompts in the ACP / Copilot / Claude chats (`pendingInputRequest`) | the agent journal (`AgentSessionJournal`) | the chat's own stream, replayed on attach | the client attached to the chat |
| SSH credential prompt (`CredentialPrompter`) | the GUI backend, deliberately (see below) | the window that started the connect | that window |

Client-side views over those owners:

- **Desktop window.** `stores/posts.svelte.ts` (the notice column, the rail's queue, the Inbox, the review archive),
  `stores/surfaces.svelte.ts` (consent and surface cards), `stores/attention.svelte.ts` (tab, dock and OS
  escalation), `stores/process-attention.ts` (raises attention from `process:activity`), `stores/interruptions` (a
  daemon restart's casualties: local by nature, see below).
- **Phone web client.** `mobile/mobile-inbox.svelte.ts` (Needs you, Done, consent cards), and the service worker
  (`mobile/push-notify.ts`) that shows Web Push notifications decided by `BeagleTerm.Web/Push/PushNotifier.cs`.

## The model

### One owner per item, settled in the daemon

A client never decides by itself that an item is settled. It sends the user's act to the item's owner and renders the
state the owner broadcasts. The owner resolves the act: first answer wins, and the act is idempotent.

- **Posts.** `post.answer` was already serialised (one answer at a time) and answered once. A post now also records
  WHERE it was settled. `PostResolved.On` is `desktop` (a local window) or `web` (a remote window, which is the web
  host relaying a phone or another browser). The daemon reads this from the connection itself
  (`ClientKinds.Of(client)`, i.e. `IsLocalWindow`), never from anything the client says. The handler that took the
  user's act sets `PostStore.ActAs(...)` for the call. Every path that resolves the post during that call records it:
  an answer through any delivery path (`AnswerDelivery`, a surface action, a round), a press, or a dismissal. The
  wire's `resolved` carries `on`.
- **Consent.** `UserConsent` already recorded who answered (`window`, `device d_… (webauthn)`, a dismissal, nobody).
  `Answer.On` maps that record to the same vocabulary, and `SettledBy(owner, id)` reads it. It reads the open entry
  first, because the record is written only after the asker wakes, and a second answer can land in that gap.
- **Activity.** The daemon's activity state is the fact. A terminal waiting on input stops waiting when the user types
  (from any client) or the program moves on. An agent idle "waiting for your next prompt" stops when a prompt arrives
  from any client or the agent starts working. Every window hears the same `process:activity`.

### Every change is broadcast, revisioned

`post.changed` and `post.removed` now go through `PostFeed`, which is shaped like `DesktopChangeFeed`:

- one monotonic `rev` per daemon process, beside `daemonInstanceId`, minted under one lock with each line queued to
  every subscriber in that order;
- one bounded queue per subscriber, drained by one task. A slow client loses frames and does not stall the store;
- every change carries the whole post, never a patch, so applying one twice is harmless;
- `post.list` answers with the `rev` it is current to. The revision is read BEFORE the list, so a change that lands
  between the two is in the list and also arrives as the next revision. It is applied harmlessly, never missed.

The client rule, in `posts.svelte.ts` and `mobile-inbox.svelte.ts`:

- a frame of the same daemon at `rev = last + 1`: apply it;
- a frame at `rev <= last`: skip it, because the list or an earlier frame already holds it;
- a gap (`rev > last + 1`) or a new `daemonInstanceId`: list the host again and skip the frame. A frame lost to a
  full queue or a dropped socket used to leave a settled question open in that window until its next reconnect;
- a frame with no `rev`, from a daemon before this change: apply it as before.

A client does not need to skip its own echo. A post change is the post's whole resulting state, and the answering
client's optimistic copy is the same post. The echo is idempotent. (`desktop.changed` skips echoes because a layout
op applied twice is not idempotent. A post is.)

The window's backend relays `post.changed` to every page (`SmHandler`'s host-wide methods), with the fields as the
daemon sent them. The web host relays the same frames to every paired device (`DeviceGate.MaySend` lists
`post:changed` / `post:removed` for the `observe` scope). So a phone that may not answer a kind of item still sees it
clear.

### Answering anywhere: races, a late answer, a changed question

The refusal a late answer gets is the item's state, not an error.

| The post is… | `post.answer` refuses with | Words |
|---|---|---|
| answered | `answered`, `on` | "Already answered on the desktop", "on the web client", or "in its terminal" |
| dismissed | `dismissed`, `on` | "Already dismissed on the web client" |
| withdrawn by the agent | `withdrawn` | "The agent took this question back" |
| its terminal ended | `poster-gone` | (unchanged) |
| resolved otherwise, or its round expired | `expired` | "This no longer takes an answer" |
| re-posted in place since the user read it | `superseded` | "This question changed since you saw it. Read it again before answering" |

`superseded` uses the new optional `seen` parameter: the post's `updatedAt` as the client rendered it. A post
re-posted by its key replaces the old one in place, under the same id, with a new question. Without `seen`, an answer
to the old wording would answer the new one. Rounds do not send `seen`, because their state machine is their own.

Consent: `surface.action` on a settled consent question refuses with `answered` and `on`, or `expired` when nobody
answered or its terminal went. It used to answer "No such surface" or "No such action".

What the clients do with these refusals:

- the desktop's `posts.answer` re-reads the post (`post:get`), puts it, and returns no error. The card shows how it
  ended: "You answered on the web client: SQLite (delivered)." or "Dismissed on the web client without an answer."
  `superseded` re-reads the post too, and DOES return its message, because the user must look again;
- the phone's `act` does the same: no error on the row, and the row re-reads into Done;
- the desktop's `surfaces.act` / `dismiss` drop the consent card on `answered` / `expired`, with no toast.
  `surface.removed` has already done the same in every other window.

### Clearing everywhere

Once the daemon broadcasts the settled state, each client derives what it shows from it:

| Signal | Clears because |
|---|---|
| Question / notice card (desktop, every window) | `post:changed` brings the answered or dismissed post; the queue and `questions` filter on its state |
| Consent card (desktop, every window, phone) | `surface.removed` |
| Tab / dock attention for an action notice | `posts.syncAttention` puts the light down when the post is read, answered or dismissed |
| Tab / dock attention for a waiting terminal (`process:<id>`) | `process-attention` lowers it on any state but `needs-input` |
| Tab / dock attention for "finished, waiting for your next prompt" (`process-done:<id>`) | **new:** `process-attention` lowers it when the terminal works again, asks, or goes. A prompt sent from the phone or another window puts every window's light down, not only that of the window the user looks at |
| OS notification (desktop) | raised by the attention store from those sources; nothing new |
| Phone inbox row | `post:changed` / `process:activity` / `surface.removed` |
| **Web Push notification on the phone's lock screen** | **new:** `PushNotifier` sends a `clear` push for an item it pushed once that item stops needing the user (answered on any client, dismissed, its terminal working again or gone). The push goes out under the item's Topic, so the push service replaces an undelivered original. The service worker closes the notification with the item's tag and sets the app badge to what still needs the user |

WebKit (iOS and macOS Safari) ends a push subscription whose pushes show nothing. There the worker REPLACES the
notification under the same tag with a silent "Answered elsewhere" one (`renotify: false, silent: true`).
Everywhere else it only closes it. The page already closes every notification when the inbox becomes visible
(`push-client.clearShown`).

## Security

Nothing in this change widens who may answer.

- Who settled an item is the daemon's reading of the CONNECTION (`IsLocalWindow`). The page cannot claim it.
- `UserConsent` stays window-only. A remote window answers a consent only with the web host's verified-device word
  (`approvedBy`, WebAuthn). The new refusal for a settled consent is given AFTER the window-only check, so a terminal
  still gets `window-only`.
- The phone's DeviceGate scopes are unchanged. `observe` receives `post:changed` / `surface:*` / `process:activity`
  and so sees items clear. `respond` answers agent questions. `approve` answers consent over `/api/consent` only.
- Refusals stay allowlisted: fixed sentences and a `reason` (the GUI relays only the reason, at most 32 characters).
  `on` is one of two words. No record carries a secret: `resolved.on` is a client kind, not a device id or a name.
- The `clear` push carries `{kind, ref, count}`, the same content-free payload as every push.

## Deliberately left where they are

- **The SSH credential prompt** (`CredentialPrompter`) lives in the GUI backend that is connecting. Its answer is a
  secret typed into that window. It must not become a daemon record, be relayed to a phone, or be answerable
  elsewhere.
- **Agent chat permission prompts** (`pendingInputRequest`) are part of the chat's own transcript in
  `AgentSessionJournal`, and one client is attached to a chat at a time. The terminal-level fact that the agent is
  blocked reaches every client as `needs-input` activity and clears when the prompt is answered. A follow-up could
  mirror a pending permission into a post so the phone can answer it, but that changes who can grant an agent a tool,
  which is a security decision of its own.
- **Interruptions** (a daemon restart's casualties) describe what THIS window's restore found. They are retired by
  Dismiss in the window that shows them.
- **Attention's "looked at"** is per window on purpose (AGENTS.md: attention clears when the user LOOKS). Looking at
  one window is not looking at another. What is shared is whether the SOURCE is still pending, and that is the
  daemon's.

## Tests

- `tests/BeagleTerm.Tests/Projects/SharedAttentionTests.cs`: the post state machine and races. The desktop answers
  and the phone is told where. The phone answers and every list shows `on: web`. Two simultaneous answers (20
  rounds) deliver exactly one answer, and the other gets `answered`. Dismissed, withdrawn and superseded refusals.
  The feed's revisions are consecutive from the list's revision. A client that leaves is dropped from the feed.
- `tests/BeagleTerm.Tests/SessionServer/CallerIdentityTests.cs`: a consent answered on the desktop, then a verified
  phone answer, gets `answered` / `on: desktop`, and a second desktop tap gets the same. Answered on the phone, the
  desktop is told "on the web client". An unanswered consent is `expired`.
- `tests/BeagleTerm.Tests/App/Web/PushNotifierTests.cs`: a pushed question answered elsewhere is cleared under its
  Topic, once. A terminal that works again or ends is cleared. What was never pushed is never cleared.
- vitest: `stores/shared-attention.test.ts` (revision order, gap and new-daemon re-list, a lost race shows the
  settled post with no error, superseded), `stores/process-attention.test.ts` (the "finished" light goes down when
  the agent works again), `mobile/push-notify.test.ts` (clear by tag, the badge, WebKit's silent replacement).
- Playwright: `tests/playwright/tests/shared-attention.spec.ts`. Two desktop pages and a phone-viewport page run
  against one backend. A question is answered in window A and clears in window B and on the phone. A question is
  answered on the phone and clears in both windows. A consent prompt is allowed in window B and clears from window A
  and the phone.
