---
title: Desktops, panes and the command bar
description: Keep typing while a server runs, give an urgent job its own desktop, open vim and htop beside the console, dock background programs, and make the same moves from the keyboard.
---

In a single-prompt terminal, a running server ties up your prompt, so you open extra windows to send a request, edit a file, or run a build. BeagleTerm separates where you type from the programs you start, so one window holds them together. If you haven't opened BeagleTerm yet, start with [your first session](../../first-session/).

## Run commands while a server stays up

![BeagleTerm command bar running curl while the orders API server and npm run build stay live](film:one-command-bar)

Each row in the **left sidebar** is a **desktop**, like a tab you use for one job. To start your dev server, type it in the **command bar** at the bottom (use your own server and address; here we run `node server.js`):

```bash
node server.js
```

The **console** above the bar lists each command and its output in its own block. A program that keeps running, or takes the whole screen, runs in a **terminal** of its own, inside its block. Starting the server puts its terminal in a block of its own, and the program has the keyboard at first. The command bar is free, so click it or press `Ctrl+Shift+Tab`, then type a request from the same desktop:

```bash
curl -s localhost:3000/orders
```

In our example, `curl` prints `500 Internal Server Error`, and the server's log line above shows it couldn't open `orders.json`. Both stay on screen together.

As you run more commands, the console keeps live work visible and folds the rest:

- Live blocks never fold away, and the console header counts what's still running (`3 live`).
- A finished block folds to one line when a newer command starts, while a failed one keeps its last three lines visible. After 12 finished blocks, the oldest fold under `N earlier commands`.
- Click a block's **Stop** button to end a program.
- A block's `×` doesn't stop the program; it keeps it running and moves it to the **dock**, the strip on the right for programs you want out of the way.

Under each desktop in the sidebar, you see its console and running programs. The command bar belongs to the desktop in front. Its first button names the [machine](../remoting/) and shell, such as `devbox · ps-bash` ([ps-bash](../bash/) is the bash that comes with BeagleTerm), followed by your folder and git branch.

## Give an urgent job its own desktop

![BeagleTerm hotfix desktop keeping a build counting when detached, and the first desktop finishing a git commit](film:desktop-per-job)

When an urgent build comes up mid-command, you don't have to clear your line or `cd` away from your folder. Put the build on its own desktop, with its own console and any terminals, chats, or files you open beside it.

Click the green `+` button at the top of the left sidebar, or press `Ctrl+T`. A new desktop opens right away under a default name like `Desktop 3` with a box to name it: type a name and press `Enter`, or `Esc` to skip. Because a new desktop starts in your home folder, move to the project and start the build there:

```bash
cd my-project
npm run build
```

Each desktop's shell has its own folder and environment variables, so `cd` or `export` here won't change either on your server's desktop. On the same machine two desktops share files, so a build here changes what the other desktop sees, though a desktop can also live on another machine.

Because the running build's terminal has the keyboard, direct shortcuts go to the program instead of BeagleTerm. Click your first desktop's row in the sidebar to go back, or move the keyboard back to the command bar (`Ctrl+Shift+Tab`) first and press `Ctrl+1`. Your half-typed line is still waiting in its command bar. To see all your desktops side by side, press `Ctrl+Alt+P`.

When you want to set a desktop aside or end its work:

- **Close:** To move a desktop out of sight, pick **Close desktop** from the `⋯` menu in the console's top right corner, which always works, or move the keyboard back to the command bar (`Ctrl+Shift+Tab`) first and press `Ctrl+W`. With programs running, BeagleTerm asks first, then detaches the desktop and leaves them running.
- **Bring back:** Find a detached desktop under **Closed here** in the sidebar and click reattach (`⟳`).
- **Shut down:** Pick **Shut down desktop…** from that same `⋯` menu, or click its shut down button under **Closed here**. Of closing and shutting down, only shutting down ends the desktop's work, and it asks first.

## Put vim and htop beside the console

![BeagleTerm opening vim in a pane beside a git log, then htop beside npm run build](film:full-screen-programs)

Full-screen programs like `vim`, `htop`, and `less` run in a console block with plain `Enter`. To open `vim notes.md` or `htop` in a **pane** to the right of the console instead, press `Ctrl+Enter`. A pane opened with `Ctrl+Enter` starts in the folder the command bar shows. In the released 1.2.0 beta 3, it starts in your home folder instead, so give a full path there; this is fixed for the next release. You can also press `Shift+Alt+N` for an empty terminal in a new pane, up to 12 panes on a desktop (counting the console).

While a program's pane has focus, there's no command bar because your keys go to that program. To get the bar back, click the console, or press `Alt+←` to move to it.

`git status` normally shows a list of changed files you can click instead of plain text, so pressing `Ctrl+Enter` on it—or on any other command with a BeagleTerm view of its own—runs the plain command in the console instead of opening a pane. In the next release, if you want a new pane anyway, press `Ctrl+Shift+Enter`: it always starts the line you typed in a new pane, even for a command with a BeagleTerm view of its own.

The pane you're in stays wide while the others shrink to narrow strips showing their last line; click any strip to switch. Drag the border between two panes to fix their sizes, or double-click it to let them follow you again.

## Keep background programs in the dock

![BeagleTerm dock holding a dev server and test watcher as small live terminals beside the command bar](film:mini-terminals)

When a server or monitor doesn't need a full block or pane, move it to the dock by pressing `Ctrl+Shift+D` in its terminal or clicking a block's **Dock** button.

A docked program keeps running, and its card shows a small live picture of its screen. Hold the pointer on a card for its program, folder, state, and last line, or click the card to bring it back at full size. See [Background tasks and the dock](../background-and-dock/).

## The same moves from the keyboard

![BeagleTerm leader key menu switching from vim to a desktop running an npm build and back](film:leader-key)

BeagleTerm's **leader key** is `Ctrl+'` (Control and the apostrophe): you press it, let go, and then press the next key. The direct shortcuts below go to the program while a terminal has the keyboard, and the leader key doesn't, so it works even inside `vim` or another program; if you pause after pressing it, a menu shows what comes next so you don't have to memorize the keys. To jump to the next desktop, press `Ctrl+'` and then `j`.

In the menu, press a key to run its command, a letter marked `+` to open a group, or `Esc` to cancel. Once you know a sequence, type it without waiting and no menu appears. Press `Ctrl+'` twice to send it to the running program itself.

| After `Ctrl+'` | Does |
| --- | --- |
| `j` | Next desktop |
| `;` | Previous desktop |
| `1`–`9` | Desktop by number |
| `d` | Open the group of desktop commands (new, close, shut down, and so on) |
| `f` | New terminal |
| `s` | Split pane |
| Arrow keys | Move between panes |
| `a` | Dock this pane |
| `h` | Close pane |
| `g` | Go to or search |
| `u` | Go to a program that's waiting for you |
| `?` | Printable sheet of every key |

The keys stay where they are unless you ask for a change with **Re-optimize my keys** in the menu's system group. Change the leader key in **Settings › Terminal › Leader key**, and put your own bindings in `~/.config/beagleterm/keys.kdl`.

BeagleTerm also has direct shortcuts you press at once, without the leader key. They work when the keyboard isn't in a terminal, except `Ctrl+Shift+D`, `Ctrl+Shift+Tab`, and `Alt+arrow keys`, which work there too:

| Do this | Keys |
| --- | --- |
| New desktop | `Ctrl+T` |
| Close the desktop, work keeps running | `Ctrl+W` |
| Go to desktop 1–9 | `Ctrl+1` … `Ctrl+9` |
| Next desktop | `Ctrl+Tab` |
| Run the line in a pane on the right | `Ctrl+Enter` |
| Always run the line in a new pane (next release) | `Ctrl+Shift+Enter` |
| New terminal in a pane | `Shift+Alt+N` |
| Move between panes | `Alt+arrow keys` |
| Move this terminal to the dock | `Ctrl+Shift+D` |
| From a terminal back to the command bar | `Ctrl+Shift+Tab` |
| To the command bar from elsewhere in the window | `Ctrl+/` |
| All desktops side by side | `Ctrl+Alt+P` |
| Choose machine or shell | `Ctrl+Alt+H` |
| Search desktops, programs and commands | `Ctrl+Alt+G` |
| Leader menu (works anywhere) | `Ctrl+'` |

## After you close the window

Your desktops, panes, docked programs, and running commands belong to the **session server**, the background program that runs your work while the window only shows it, so closing or reloading the window keeps them. A line you've typed in the command bar but haven't run can be lost. See [Persistence](../persistence/).
