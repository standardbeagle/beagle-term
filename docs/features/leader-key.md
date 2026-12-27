# The leader key and its menu

Press `Ctrl+'`, then one or two keys, to reach any command of the app. It works everywhere, inside a
running program too. Pause and a menu lists the keys of the level you are on; type from memory and no
menu appears.

| Key | Does |
|---|---|
| a group's key | down one level (`+pane`, `+view`, …) |
| a command's key | runs it |
| an arrow, a digit (top level) | the pane that way, the desktop with that number |
| `Space` (top level) | the app menu, from inside a program too: arrows move, `Enter` runs, `Esc` goes back to where you were |
| `?` | every key on one sheet |
| `Backspace` | up one level; at the top, cancels |
| `Esc`, `Ctrl+'` while the menu shows, ×, a click outside | cancels |
| `Ctrl+'` twice, before the menu shows | sends it to the program (a terminal receives `'`) |
| anything bound to nothing | the menu says so; the key never reaches the program |

`Ctrl+B`, the old prefix, goes to the program again (readline, a nested tmux). The first time it is
pressed, the window says where the prefix went.

The physical key is matched first (the key right of `;` on a US board), so `Ctrl+'` works whatever
that key types on your layout; a layout with its apostrophe elsewhere also gets it where its own `'`
is. Keys after the leader are physical positions, labelled with your layout's characters.

## The inbox, the backlog and projects

Three groups reach these views without the mouse. A command opens its view when it is not showing, acts on
the selected item, and leaves the selection on it, so commands can follow one another. In the view itself
the arrows, `Home` and `End` move, `Enter` opens, and `Esc` puts the keyboard back where it was.
The project commands open the project's page. Next and previous project keep the section the keyboard is on.
The backlog's commands open **Next days**, or stay on a project's page when one is open; add opens its form over
whatever is in front.

| Group (first key) | Commands |
|---|---|
| `+inbox` (`,`) | open, next, previous, next that needs an answer, answer (the item's own button), go to its terminal, dismiss |
| `+backlog` (`C`) | open, next, previous, go to its terminal, move up, move down, retry, add, pause or resume its project, pause or resume the whole backlog, remove (asks first) |
| `+projects` (`T`) | open the active terminal's project, next, previous, next section, previous section, go to its terminal, the list of projects |

`+browser` has your browser's profiles (Chrome, Edge, Brave, Chromium on this computer) and the system default: pick one and web
and sign-in pages open there from then on. The same choice is in **Settings › General › Browser**. Without such a browser the group
is not there.

The commands in the table are in **Go to** too, by name. An action that does not apply (retry on a running item, any of
them on an empty list) says so and changes nothing.

## Settings

**Settings › Terminal › Leader key** moves the leader: `Ctrl+B` restores the old prefix, `Ctrl+A`,
`Ctrl+Space`, `Ctrl+]`, or off.

## How keys are chosen

Each command has a weight: a reasoned default ranking, plus how often you have used it. The most used
commands of all get a single key; the rest sit in their group. On each level the assignment minimises
the sum of weight times effort of the key (home row first, strong fingers first), and between commands
used about as often the mnemonic letter decides (`assign.ts`).

The first keys are the defaults on a new layout: easier free keys than these would have moved a key in use, so
these groups took what was left. The fixed keys (arrows, digits, `Space`, `?`) are never given to a command and never move.

Once chosen, your keys stay. **Re-optimize my keys** (in `+system`) computes them again from your use,
shows every key that would move, and changes nothing until you apply (with fewer than 50 counted runs it
also says there is little to go on). **Restore previous keys**, in the same dialog, takes it back.

Counts are local: a command id and a number, in the app's own database. No arguments, paths or text,
and nothing is sent anywhere, whatever the telemetry setting.

## keys.kdl

Your own bindings, in `~/.config/beagleterm/keys.kdl` (or the file `BEAGLE_KEYS_FILE` names). Read
when the window loads. A key is written as the character it types. A binding wins over the computed
key; one that cannot apply is listed at the top of the key sheet.

```kdl
leader "ctrl+b"              // optional; wins over the setting
bind "j" "desktop:next"      // at the top level
bind "v" "view"              // a group, by its id
group "pane" {
    bind "s" "pane:split"
}
```

## The tree and the key sheet

**Key sheet** (`?` at the top level) shows every key on one printable sheet, drawn from the same layout
as the menu. `F1` lists them too.

A source outside the built-in tree adds a group with `contributeLeaderGroup` (`lib/leader/tree.ts`).
A feature that is not the core's adds its commands this way, from `components/<feature>/leader-entry.ts`. The registered UI actions are meant to join through it too; nothing registers them yet.

## Where it is

| Piece | File (under `src/BeagleTerm.Frontend/src/lib`) |
|---|---|
| Chord, key effort | `leader/keys.ts` |
| The tree | `leader/tree.ts` |
| Key assignment | `leader/assign.ts` |
| State machine | `leader/machine.ts`; model `tests/Statewalk/models/checked/leader-menu.kdl` |
| Timer, counts, learned keys | `stores/leader.svelte.ts` |
| Menu, key sheet, re-optimize | `components/leader/` |
| Inbox, backlog and project commands | `components/rail/leader-entry.ts`; the open view answers through `stores/view-nav.ts` |
| App menu | `components/AppMenu.svelte` (`openFromKeyboard`) |
| `keys.kdl` | `src/BeagleTerm/App/Handlers/KeyConfigHandler.cs` |
