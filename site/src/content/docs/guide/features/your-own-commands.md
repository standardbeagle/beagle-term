---
title: Your own commands in the window
description: Add your own actions to BeagleTerm's menus, show results in a toast or terminal, and install actions to keep them.
---

You can add your own commands to BeagleTerm's menus and run them with a click. Each menu entry you add is called an **action**. Every BeagleTerm terminal includes `bctl`, BeagleTerm's command-line tool. You add an action with `bctl action register`.

## Your first action

![Adding Count TODOs and Show TODOs to the src folder menu with bctl, seeing 3 TODO lines, and pressing Allow to install](film:own-command)

Suppose you want to count `TODO` lines in a folder. On Windows, the examples on this page need WSL because they use `sh` and `grep`. An action itself can run a program or script Windows can start, such as `pwsh -File script.ps1`.

Type `/x bash` in the command bar, the input line at the bottom of the window, to open a terminal. Then register the action:

```sh
bctl action register count-todos --title "Count TODOs" --target folder -- \
  sh -c 'n=$(grep -rI TODO . | wc -l); bctl action result --toast "$n TODO lines in ${BEAGLE_ACTION_PATH##*/}"'
```

Open the `⋯` menu at the right of the status bar and choose **Show file tree**. Right-click a folder and choose **Count TODOs**. BeagleTerm's own **New agent here…** in that menu is an action of the same kind. A toast appears at the bottom right for 5 seconds with the title **Count TODOs** and text like `3 TODO lines in src`.

The action lives only as long as the terminal that registered it.

Each part of `bctl action register` has one job:

- `count-todos` is the action's ID.
- `--title "Count TODOs"` sets the label in the menu.
- `--target folder` adds the action to the folder right-click menu.
- Everything after `--` is the command BeagleTerm runs.
- `BEAGLE_ACTION_PATH` holds the folder you clicked.
- `bctl action result --toast "..."` shows your message in a toast.

BeagleTerm runs the command after `--` directly, not through a shell. Pipes, `$VARIABLES`, and quotes need `sh -c '...'`.

If the command exits `0` without calling `bctl action result`, nothing appears. When the command fails, a toast says `"Count TODOs" failed` with the exit code and the last line the command printed.

## Show output in a terminal

You can't open an action's own output. Call `bctl action result --open-terminal --cwd DIR --title TODOs -- COMMAND` to open a terminal beside you instead. Use a program that stays open, such as `less`:

```sh
bctl action register show-todos --title "Show TODOs" --target folder -- \
  sh -c 'bctl action result --open-terminal --cwd "$BEAGLE_ACTION_PATH" --title TODOs -- sh -c "grep -rnI TODO . | less"'
```

The outer `sh -c` runs when you click **Show TODOs**, while the inner `sh -c` runs in the new terminal because `|` needs a shell there too. Double quotes inside single quotes keep the two shells apart.

## Where actions appear and what they receive

Pass one or more `--target` values to pick which menus show your action:

- `folder` puts the action in a folder's right-click menu in the file tree.
- `palette` puts the action in the **Actions** section of the palette (`Ctrl+Alt+G`) once you type two letters or more.
- `project` puts the action in a project's menu in Projects (beta).
- `worktree` puts the action in a git worktree's menu in Projects (beta).

`--target` picks the menu, and `--when` limits when that menu offers the action. `--when repo` offers the action only inside a git repository. `--when worktree` offers the action only on a linked git worktree. The default is `any`.

An action runs on the computer or host where you registered it, with your usual environment. It starts in the folder you clicked, or in your home folder if you launch it from the palette while no terminal has focus. BeagleTerm also sets `BEAGLE_ACTION_REPO` to the repository's root and `BEAGLE_ACTION_BRANCH` to the branch.

Actions also work on WSL and SSH hosts running a session server, the program that holds your sessions on that host. Each action belongs to its host, so it isn't offered for folders on another host. See [Remoting](../../features/remoting/).

## Keep, list, and remove actions

To keep an action after its terminal ends, put `--install` before the `--`:

```sh
bctl action register count-todos --install --title "Count TODOs" --target folder -- \
  sh -c 'n=$(grep -rI TODO . | wc -l); bctl action result --toast "$n TODO lines in ${BEAGLE_ACTION_PATH##*/}"'
```

Before installing, BeagleTerm asks **Add an action to your menus?** and shows the exact command. **Allow** installs the action. **Deny** declines it. **Later** puts the question away unanswered for now. The terminal keeps waiting, and the status bar says something needs you. If the question goes unanswered for 10 minutes, BeagleTerm declines the action.

An action runs with your rights, like anything you type. Read the command before you press **Allow**. A relative path like `./build.sh` means the script of the folder you clicked. In a repository you just cloned, that is somebody else's script.

You can list or remove actions from a terminal or Settings:

- `bctl action list` shows your actions.
- `bctl action remove count-todos` removes an action. When a terminal removes an installed action, BeagleTerm asks you first too.
- **Settings > Add-ons** lists every action, including actions that go away with their terminal. Each action has a switch that takes it out of the menus without removing it. **Remove…** removes the action.

For full `bctl` usage, see [bctl](../../reference/bctl/).

## Troubleshooting

If an action isn't in a menu, check these reasons:

- The terminal that registered the action has ended.
- The action's switch is off in **Settings > Add-ons**.
- The folder is on another host.
- The folder doesn't match the action's `--when` condition.
- You opened the palette and typed fewer than two letters.

If you click an action and nothing happens, the command ended with `0` and never called `bctl action result`.
