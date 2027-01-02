# Claude accounts

For someone with more than one Claude subscription. When the account your sessions run on is nearly used up, BeagleTerm shows
one card: which account, which to use next and why, and one button. The button starts Claude Code's own sign-in on each host
that needs it and opens the page in the next account's browser profile. You press **Authorize**. Running sessions, and their
subagents, use the new account from their next request. Nothing is restarted.

## Set up, once

**Settings → Claude accounts.** For each account choose the Chrome, Edge or Brave profile it is signed in to, or make a new one.
"Open claude.ai there" opens the page so you can sign in yourself.

| Setting | Default | |
|---|---|---|
| Switch offers → Offer at | 99% | Per account, of its fullest limit (weekly, 5-hour, …) |
| Switch offers → Earlier offer | off | Per account, a first offer sooner |
| Open the sign-in page by itself | off | At this percentage, BeagleTerm opens the sign-in page automatically on Windows if you have been idle for at least 10 seconds. Otherwise, including on Linux and macOS where idle time is unavailable, it prepares the page and marks it ready on the card. Automatic opening uses only usage figures from the host that supplied them when you enabled this setting. |

How much each account has used comes from [`ai-usage`](https://github.com/standardbeagle/beagle-term-utils) on any connected
host. Without it nothing is offered by itself.

## What a switch does

1. On every connected host, BeagleTerm asks Claude Code who each config folder is signed in as (`claude auth status`), and finds the
   Claude sessions running on it. The card switches the folders that are on the account running out **and** have Claude running.
   Others are listed, and can be switched too.
2. `claude auth login` starts on each of those hosts at once. A folder holds one sign-in, so the new account replaces the old one there.
3. The pages open one after the other in the next account's profile, on the computer the window is on. A page returns to a
   `localhost` port of its host, which BeagleTerm holds at the same number here, as [`bctl port forward`](port-forward.md) does.
4. When a login ends, the host asks `claude auth status` again. That answer is what the card says: switched, signed in as somebody
   else (the profile is signed in as that account; the other pages are not opened), or not switched.
5. Sessions that had already stopped on the limit are listed. **Resume** types `continue` into each, and only into one whose
   screen still says it stopped, never over a line you have not sent.

A session keeps the config folder it was started with. With an account signed in to a folder of its own (`~/.claude-accounts/<name>`),
new sessions started with `CLAUDE_CONFIG_DIR` set to it use that account with no browser at all; the card says where that is so.

A sign-in ends 30 days after it was made, whether it is used or not.

## Which account agents start on

Agents BeagleTerm starts itself (the backlog's, a chat's threads, and the one that writes plans) each ask `ai-usage pace --agent` for the
account to start on. That is one account at a time, and one with a cap in `claudeCaps` counts as empty at its cap, so the rest of it stays
yours. The sessions you start yourself are not capped.

A conversation keeps its account for life: the daemon remembers its config folder and uses it again whenever that conversation is resumed.
A daemon that runs as root or elevated keeps no resume records, so it remembers no account either (`BEAGLE_RESUME_ALLOW_ELEVATED=1` allows both).
When no account has room, claude's agents wait and the backlog says why, account by account; work for `agy` goes on. An agent that is
already running is never moved or stopped. On a host without `ai-usage`, or with a version that does not know `--agent`, agents start as they always did.

**A new account needs no first start of its own.** An account folder that is only signed in still has Claude Code's first-run page and its
question about the project's folder ahead of it. Before an agent of the backlog or a chat's thread starts there, BeagleTerm repeats in the folder's `.claude.json` what you
answered in your normal Claude (`~/.claude.json`): that the first run is done, and that this project is trusted. It changes nothing else
there, keeps the file readable by you alone, and does not open the file with the sign-in. What you have not answered yourself is not
answered for you: a backlog item then fails with the reason, and "Try again" starts it once you have. A worktree BeagleTerm made is trusted, as before.

## Accounts that share their conversations

The `projects` folder of each account in `~/.claude-accounts` is expected to be `~/.claude/projects` itself, by a bind mount or a link, so that
every account has every conversation. Where the mount did not come up, the empty folder beneath it is there, and Claude Code would begin a new history in it.

So on Linux, before BeagleTerm starts or resumes `claude` on an account of `~/.claude-accounts`, it compares the two folders by device and inode. When they
are not the same, claude is not started, and the message says how to bring the folder back: `sudo systemctl start '<unit>'`, with the
unit named in the `NOT-MOUNTED.txt` of the folder beneath, or dev-setup's `deploy-claude-accounts.sh`. This counts for terminals, chats, agents of the
backlog and the short calls BeagleTerm makes itself. An item of the backlog says why and is tried again every five minutes. A line that resumes claude in a restarted shell waits until the folder is back.

An account whose `projects` is a folder of its own, or that has none, is refused too, also on a machine without dev-setup. To share, make it a link:
`ln -s ~/.claude/projects ~/.claude-accounts/<name>/projects`. To keep an account's conversations apart, put its config folder
somewhere else: folders outside `~/.claude-accounts` are not checked. Signing in is not checked either.

It does not see a `claude` you type into a shell yourself, one in the command line of a shell (`bash -c "claude"`), or one that an ACP agent of `/acp` starts.

## From a chat that is signed out

A `/claude` chat whose sign-in has expired has its own **Sign in** button ([AI integration](ai-integration.md)). It signs in the config folder
that chat runs on, with whichever account you authorize. The page opens in the account's browser profile when the account is known and
has one, else in your default browser. Every chat of that host and folder that waits for a sign-in then goes on.

## From a phone

The card is also a notice, in the Inbox and on a paired phone. Its button opens the sign-in page **on your computer**. Authorize has
to be pressed there: the page returns to that computer, and the browser profile is on it. The notice says so. With no
BeagleTerm window open on the computer, the button says that instead.

## What BeagleTerm does not do

- It never presses Authorize, and never controls the browser or the page.
- It never opens a sign-in file, a cookie or a saved password. Of a browser it reads each profile's folder and name from `Local State`.
- An agent cannot start a sign-in: `claudeacct.login` is taken from the local window only.
- It opens nothing but Claude Code's own request: the right page, client and return address, checked on the host.

## From a terminal

`bctl claude accounts` lists the accounts, how much each has used and its browser profile. `bctl claude profile <email> <profile>` sets the
profile of an account that has none. `bctl claude card` shows the card again after it was closed. No command starts a switch: that is the button's.

To have the card in the command palette too, add it as a [UI action](ui-actions.md):

```sh
bctl action register claude-card --install --title "Switch Claude account" --target palette -- bctl claude card
```

## Where it is implemented

| Piece | Where |
|---|---|
| `claudeacct.*`: folders, sessions, the login and its verdict, resume | `SessionServer/Capabilities/ClaudeAccounts/` |
| The check before a start | `ClaudeAccountMount`, in the same folder |
| The card's decision, the switch, browser profiles | `BeagleTerm/App/ClaudeAccounts/` |
| Commands | `tools/bctl/claude.go` |
| Card and settings page | `lib/components/ClaudeAccountCard.svelte`, `settings/ClaudeAccountsSettings.svelte`, `lib/utils/claude-accounts.ts` |
| The notice | `HostNotices.ClaudeAccountLow` |
| State models | `tests/Statewalk/models/checked/claude-account-switch.kdl`, `claude-account-two-windows.kdl` |

The decision is the window backend's and not a daemon's: a daemon sees its own host only, and the browser is on the window's computer.
E2E runs a fake `claude` and a fake browser (`tests/playwright/tests/claude-accounts.spec.ts`).
