# Keyboard focus

`centerFocus` (`src/BeagleTerm.Frontend/src/lib/stores/center-focus.svelte.ts`) owns the focus rules
below, except for chat focus requests. Components report what happened and let the owner decide
where focus goes. `AiChat` handles its own focus requests as described in rule d.

Tests cover the rules only partly: `center-focus.contract.svelte.test.ts` (no `describe` for rules
e, f or g; b/c share one and h has two) and `tests/playwright/tests/focus.spec.ts` (in the real
app, using a typed sentinel that must appear in the right place and nowhere else; no test for rule
i or for rule e's user-split, kill or dock focus).

## Vocabulary

- **Lost focus**: the active element is the body, nothing, or an element that cannot take a key
  (on a hidden desktop, parked, disconnected). `focusIsLost`.
- **Typing target**: a text field, a textarea, a contentEditable, a CodeMirror editor or an xterm.
  `isTypingTarget`. A button, a checkbox or a rail row is not.
- **User act**: a keystroke or click of the user's that asks for the move: switching a desktop,
  submitting a command, opening a layer, splitting a pane, "Go to source", `bctl desktop
  focus`. A **request** (`centerFocus.request`) is a user act; it waits (up to 10s) for its target
  to mount and is dropped if the user moves focus somewhere else meanwhile.
- **Offer**: something that happened on its own (a session came up, a process exited, a pane
  closed). `centerFocus.offer` lands only where it cannot take the keyboard from anyone: from lost
  focus, from inside what ended, or (for a desktop the user just made) from a non-typing element.
  It never replaces a pending request and never lands under a modal.

## The contract

**a. Desktop switch.** Click, Ctrl+1..9 / Ctrl+Tab, the rail, `bctl desktop focus`, or a tab
close moving to its neighbour: focus lands on the element it was last on in that desktop
(remembered per desktop on every `focusin`), else the front's primary input. It is applied
synchronously as the switch is noted, so there is no frame in which a key goes to the previous
desktop or to the body. Never a hidden desktop's element.

**b. Processes the user started.** A submit records an intent (`noteSubmit`). The PTY that
command opens claims it once bound (`claimSpawn`): granted only if focus is still where the user
left it (the input, the block, or nowhere), the desktop is on screen and no modal is up. A command
that opens no PTY leaves focus in the input. When the process exits, focus goes back to that
pane's input (`handBack`), only if it was in the terminal or lost. Local, WSL and SSH are the same
path; a slow remote bind changes when the claim happens, not whether.

**c. Nothing else steals focus.** Agents (`bctl` / MCP: chat, editor, viewer, split),
tmux `split-window` / `new-window`, restore, other windows, surfaces, consent and permission
questions, inbox prompts and toasts may draw attention (ring, badge, flash) but never move the
keyboard. A dialog that appears while the user types is shown without focus
(`claimDialog` defers it); "jump to blocked" brings it forward (`takeDeferredDialog`). The one
exception is an explicit request to be shown something: `desktop focus`, "Go to source".

**d. Overlays and dialogs.** A layer the user opens (editor, viewer, database) takes focus when it
mounts (`noteOpen` → `claimOpen`). Chats use their own `session.focusRequest`, checked with
`focusIsLost`/`focusMovedSince`, and `AiChat` calls `.focus()` itself. While a chat's message
box is closed (the chat still starts, or a turn of an agent without a queue runs) the chat's frame holds
the keyboard for it, and the box has it as soon as it opens; the card of an approval or a question gives
it back the same way (`message-box-keyboard.ts`, [the model](../states/chat-message-box.md)). Closing or Esc returns focus
to exactly the element it came from if it still exists (`focus-return.ts`), else rule a. That return
happens only when focus was in a layer or lost: an agent closing an editor while the user types
elsewhere moves nothing. Focus traps release on close.

An editor, viewer or database layer hides the terminal layer under it (`visibility: hidden`), which
blurs whatever the user was typing in, whoever opened the layer. The keyboard then goes to the
covering layer's root (`OverlayStack`, `tabindex="-1"`), which takes no text: it is neither lost
to the body nor typed into the file an agent opened. Closing the layer hands it back.

**e. Panes.** A split the user made gives the new pane focus; an agent's or tmux's does not.
Killing the focused pane, docking or undocking it leaves focus on the body; the center then offers
itself (rule a's fallback).

**f. Startup, restore, reload.** One target: the active desktop's front, offered once its server
mounts. Restored chats, viewers, editors and terminals do not focus themselves. Once the user has
clicked or typed, nothing automatic moves focus.

**g. Window refocus.** When the OS window regains focus and focus was lost, it returns to the
remembered element of the active desktop.

**h. Typeahead.** What is typed first reaches the program first. While a request is pending and
focus is lost, printable keys, Enter, Backspace and pasted text are captured (up to 256, and 64 KB
of pastes) and put into the target the moment it has the keyboard, whoever gave it: the request
itself, or the new terminal's own claim. A field gets them as text, a terminal through its type
sink, a paste as a paste. The command input's text goes in before them. Keys typed into the input between submit and a
PTY binding move into the PTY. That ends once the program has had the keyboard: a line typed after going back to the
input stays there, also when the program gets the keyboard again. It also ends when the program's terminal is taken
away (docked, moved, hidden) for longer than a redraw takes. A terminal that shows a program that was running before
never gets such a line, nor does one that opens after a later command was submitted (its own waited in the queue, or
its host was slow to answer), nor a terminal no typed line opened (Split right, Resume, Start again).
A line already in the input when a block's Rerun is pressed stays there too. A pane opened by Ctrl+Enter
that comes up after a later command opens without taking the front from the input. Keys typed into an xterm before its
process binds are held and sent once it does. A request for another desktop discards the buffer, so keys never reach a stale
target. An Enter typed into the input before the terminal exists submits what was typed as a
queued command (command queueing, by design), not as input to the program being started.

**i. Going to one terminal.** A console can show several terminals at once. When the user goes to
one of them ("What needs me", the needs-you count, a rail, Inbox, project or fleet row), the request
names its block (`executionId`) and only that terminal takes the keyboard. Until it is on screen,
whatever had the keyboard gives it up and typed keys are held for the asking terminal, so an answer
cannot reach another agent. A terminal that focuses itself meanwhile does not keep the keyboard, and
the desktop switch the act caused does not restore an older place. A click on something else ends
the wait. If the terminal does not come within the 10s, the held keys are dropped, not typed
elsewhere. The block's end is scrolled into view with it (`requestRevealLatest`).

## Adding something that focuses

Do not call `.focus()`. Decide which fact you have:

| You have | Call |
|---|---|
| The user asked to go somewhere | `centerFocus.request(desktopId)` |
| The user asked for one terminal of a console | `centerFocus.request(desktopId, { executionId })` |
| Something finished or appeared on its own | `centerFocus.offer(desktopId, ...)` |
| A layer the user opened is mounting | `noteOpen` where it is opened, `claimOpen` where it mounts |
| A dialog appeared | `claimDialog(el)`, `releaseDialog(el)` on destroy |
| A terminal spawned / exited | `claimSpawn` / `handBack` |
