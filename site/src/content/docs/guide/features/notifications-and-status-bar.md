---
title: Notifications and the status bar
description: When BeagleTerm signals you, how to make a build report completion, and how to add status-bar items.
---

Start a long build and switch away, and you keep checking or forget it. BeagleTerm watches each **desktop** (a sidebar tab with its own terminals) for prompts and failures. It also puts live readings on the status bar along the bottom.

## What signals you without setup

Without setup, BeagleTerm signals you in four cases:

- A terminal waits on an AI [coding agent](../../features/coding-agents/) question or a prompt BeagleTerm recognizes, such as `y/n` or a password.
- A coding agent finishes a turn of at least 5 seconds.
- A build, test, or lint fails at the **command bar** (the input line at the bottom). BeagleTerm recognizes common build, test, and lint commands by their name, such as `npm test` or `cargo test`. Commands in `bash` or `zsh` aren't followed.
- A program sends an `OSC 9`, `OSC 777`, or `OSC 99` sequence (the escape sequences programs use for notifications).

A passing build stays quiet because BeagleTerm doesn't signal when a command simply succeeds. The next section changes that.

## Tell me when it's done

![BeagleTerm tab list showing a blue dot when a build run through tell finishes, and again when npm test fails](film:notifications)

[`bctl`](../../reference/bctl/) is BeagleTerm's command-line tool in every BeagleTerm terminal. `bctl activity status` lets a program say whether it is working, done, or failed. Run `bctl activity status` in a real terminal opened with `/x bash`, because typing it at the command bar raises nothing.

Add `tell` to `~/.bashrc` or `~/.zshrc`:

```bash
tell() {
  bctl activity status working --msg "$*"
  if "$@"; then
    bctl activity status done --msg "$* finished"
  else
    bctl activity status error --msg "$* failed"
  fi
}
```

After saving the function, open a new terminal or run `source ~/.bashrc`. On a desktop named `build`, run:

```bash
tell npm run build
```

The command itself has to run for at least 5 seconds, no matter how long you were away. On another desktop, `build` gets a small blue dot on its row in the sidebar when the build finishes. With the window in the background, your OS also shows a notification titled `Finished on build`.

For the quick way on a single command without setting anything up, append `printf` in `bash`:

```bash
npm run build; printf '\033]777;notify;Build;done\007'
```

Using `;` notifies whether the build passed or failed, while `&&` notifies only when the build passed.

## Where signals show

- **You're looking at the desktop that signaled.** Nothing shows while the window is in front, because you can see the terminal.
- **You're on another desktop.** The signaling desktop's row gets a **needs input** mark when something waits for you. A **news** mark (the small blue dot) means something finished or sent a notification, and opening the desktop clears news.
- **The window is in the background.** You also get a system notification. Windows flashes the taskbar, and Linux needs `libnotify`.

BeagleTerm has no switch for system notifications, and whether Focus Assist or Do Not Disturb hides one is up to your OS. The desktop has to be open in this window. A paired phone can get a push too; see [Phone access](../../features/phone-access/).

## Sound

BeagleTerm can chime when a terminal or coding agent waits while you're on another tab or window. Open **Settings > General > Notifications** (`Ctrl+,`) and enable **Sound when something needs you**. The chime is off by default.

## The status bar

![BeagleTerm status bar changing from 142 passed to 3 failed, which focuses the test terminal on click, beside a Load item](film:status-bar)

The status bar's left side shows only problems, like a lost connection with **Reconnect**. The right side shows `N need you` and `N working` when there are any, the version, and a `⋯` menu. Items that don't fit move into the `+N` button.

### Push an item from a terminal

You can push items from a terminal BeagleTerm started, on this computer or on a WSL or SSH host running a session server (the program holding your sessions; see [Remoting](../../features/remoting/)), but not inside a plain `/ssh` login. End a script with `bctl status set` so its result stands on the bar whichever desktop you're on:

```bash
bctl status set tests "142 passed" --tone ok --title "Last run: 142 passed, 0 failed"
```

`tests` is the key, so reusing `tests` replaces the item. `--title` sets a tooltip, and `--tone` adds a colored dot. Clicking an item brings its terminal to the front. Run `bctl status clear tests` to remove an item; items also clear when their terminal ends. Each terminal holds up to 8 items, and each host holds up to 64.

### Run a command on a timer

To show a reading with no terminal open, let BeagleTerm run a timed command. The command stays after a restart, and it runs only while the window is connected.

1. Open **Settings > Add-ons** and click **+ Add add-on**.
2. Pick **Status-bar command** under **What to add**.
3. Set **Label** to `Load` and **Command** to `cut -d' ' -f1 /proc/loadavg`.
4. Set **Runs** to **Every…**, enter `5` for **Every (seconds)**, and click **Add add-on**.

That Linux command prints system load. Windows and the macOS preview accept any one-line command. The bar shows the last printed line, such as `Load: 0.42`. You can set any interval from 2 seconds to 24 hours, counted from the end of the previous run.

BeagleTerm runs the command without your shell profile. The command keeps your account's usual `PATH`, so only aliases and `PATH` changes made in `.bashrc` are missing. A failing, silent, or timed-out command shows a warning dot whose tooltip says why. You can add up to 16 commands.

## When nothing shows up

- **No system notification appears.** One comes only while the window is in the background. Focus Assist or Do Not Disturb can hide notifications, and Linux needs `libnotify`.
- **A failed build in `bash` or `zsh` stayed quiet.** BeagleTerm follows build, test, and lint commands only at the command bar.
- **`tell` stayed quiet.** The command itself has to run for at least 5 seconds, no matter how long you were away. Running `tell` at the command bar raises nothing, because `tell` needs a real terminal like `/x bash`.
- **A status item is missing.** Items that don't fit move into the `+N` button, and `bctl status set` doesn't work in a plain `/ssh` login.
- **A timed item shows a warning dot.** The command failed, printed nothing, or timed out, and its tooltip says why.
