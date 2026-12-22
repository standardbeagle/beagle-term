# The leader key and its menu

Press `Ctrl+'`, then one or two keys, to reach any command of the app. It works everywhere, inside a
running program too. Pause and a menu lists the keys of the level you are on; type from memory and no
menu appears.

| Key | Does |
|---|---|
| a group's key | down one level (`+pane`, `+view`, …) |
| a command's key | runs it |
| `Backspace` | up one level; at the top, cancels |
| `Esc`, `Ctrl+'` while the menu shows, ×, a click outside | cancels |
| `Ctrl+'` twice, before the menu shows | sends it to the program (a terminal receives `'`) |
| anything bound to nothing | the menu says so; the key never reaches the program |

`Ctrl+B`, the old prefix, goes to the program again (readline, a nested tmux). The first time it is
pressed, the window says where the prefix went.

The physical key is matched first (the key right of `;` on a US board), so `Ctrl+'` works whatever
that key types on your layout; a layout with its apostrophe elsewhere also gets it where its own `'`
is. Keys after the leader are physical positions, labelled with your layout's characters.

## Settings

**Settings › Terminal › Leader key** moves the leader: `Ctrl+B` restores the old prefix, `Ctrl+A`,
`Ctrl+Space`, `Ctrl+]`, or off.

## How keys are chosen

Each command has a weight: a reasoned default ranking, plus how often you have used it. The most used
commands of all get a single key; the rest sit in their group. On each level the assignment minimises
the sum of weight times effort of the key (home row first, strong fingers first), and between commands
used about as often the mnemonic letter decides (`assign.ts`).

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

**All keys** (`?` at the top level) shows every key on one printable sheet, drawn from the same layout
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
| `keys.kdl` | `src/BeagleTerm/App/Handlers/KeyConfigHandler.cs` |
