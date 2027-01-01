---
id: git-integration
title: Git Integration
sidebar_label: Git Integration
sidebar_position: 3
---

# Git Integration

BeagleTerm's shell has git commands that return objects, not text. Five of those objects open a
**widget panel**: a live view next to your terminals that stays bound to the repository it came
from and lets you act on that repository.

Typed at the command bar, `git status`, `git log` and `git blame` open these views too; `Ctrl+Enter`
runs git itself, and so does any option the view does not know
([Enhanced commands](enhanced-commands.md)). In a script, plain `git` is always the real git: call
the function — `Get-GitStatus`, not `git status` — to get an object. The functions run in whichever session you type them into (local, WSL or SSH), on the host that owns
the repository.

## Commands that open a panel

| Command | Panel | What it shows |
|---|---|---|
| `Get-GitStatus` | Git status | The branch, ahead/behind, staged, unstaged and untracked files, and diffs, plus Log, Branches, Stash, Tags, Reflog and Restore points tabs |
| `Show-GitDag [-Count 50] [-All]` | Commit graph | The last `Count` commits of HEAD (or of every ref with `-All`) as a lane graph, with commit details and range selection |
| `Show-GitHistory <base>` | Rebase preview | Your commits before and after a rebase onto `<base>`. A typed `git rebase <base>` opens it too ([enhanced commands](enhanced-commands.md)) |
| `Get-GitBlame <path> [-StartLine n] [-EndLine m]` | Blame | Authorship line by line, with author totals |
| `Start-GitBisect`, `Step-GitBisect`, `Get-GitBisectStatus` | Bisect | The commit under test, progress, and good, bad and skip actions |
| `Get-GitMergeState` | Conflicts | A merge, rebase or cherry-pick in progress, each conflicted file, and resolve, continue and abort actions |

The other commands return plain objects you can pipe, filter and format. They include
`Get-GitLog`, `Get-GitBranch`, `New-GitBranch`, `Switch-GitBranch`, `Get-GitStash`, `Push-GitStash`,
`Get-GitTag`, `New-GitTag`, `Get-GitReflog`, `Merge-Git` and `Start-GitRebase`.

### A panel is bound to one repository

A panel binds to the session and the **worktree root** it was produced in, and it stays there.
Running the same command again in the same repository refreshes the existing panel. Running it
after a `cd` into another repository opens a second panel. A panel never silently follows your
working directory.

There are two ways to stop a panel:

- **Disconnect** freezes it. The view stays on screen but stops querying the repository.
  Reconnect picks up where it left off.
- **Close** removes it.

## The git status panel

The panel has seven tabs. Number keys `1` to `7` switch between them when the panel has focus.

- **Changes:**
  - Stage or unstage a file, a single hunk, or everything.
  - View the diff for a file.
  - Write a commit message and commit.
  - Fetch (with prune), pull and push from the header. While one runs, its button shows for how long, and **Cancel**
    beside it ends it. You can stage and commit during a fetch or a push, look at another desktop, or close the panel: it
    goes on. A pull can be cancelled while it downloads, and not while it merges. The remote may already have a push
    that you cancel.
- **Log:** the last 15 commits. Click one to expand it and see its files and statistics. Each
  commit has three actions:
  - **Cherry-pick** applies the commit to the current branch.
  - **Tag…** opens the Tags tab set to tag this commit.
  - **Branch here…** opens the new-branch form with this commit as its start point.
- **Branches:**
  - Local branches, plus remote ones when **Remote** is ticked.
  - **+ New branch** creates a branch from HEAD or from any start point you type.
  - Each branch other than the current one has **Preview rebase** (see the result first),
    **Merge** (merge it into the current branch) and **Rebase onto** (rebase the current branch
    onto it).
- **Stash:**
  - Stash the working tree, with an optional message and optionally including untracked files.
  - Each stash has **Pop**, **Apply** and **Drop**.
- **Tags:**
  - Create a tag at HEAD, or at the commit you picked from the Log. Adding a message makes it an
    annotated tag.
  - **Delete** a tag.
- **Reflog:**
  - The last 50 moves of HEAD.
  - **Branch here** recovers a lost commit by creating a branch at it.
- **Restore points:**
  - The commits each branch had before you applied a [rebase preview](#apply-it), newest first, with how many of them
    are on none of your branches and tags. A copy on a remote doesn't count, because your next push can take it away.
  - **Go back** puts the branch you are on back on those commits, after telling you how many commits leave the branch and
    which [stacked branches](#stacked-branches) go back too.
    Where it was becomes a restore point too. When files differ, `git checkout` changes them, under the same rules as
    for [Apply](#apply-it).
  - A restore point stays until you **Delete** it. After that, git can clean up the commits that are on no branch or tag.
    If more commits depend on it by then than you were shown, nothing is deleted and the list is read again.
    If you rewrote history to take a secret out, the old commits still hold it until you do.

Branch and tag names are checked as you type, against the same rules as `git check-ref-format`.

### Confirmation

Some actions change history or throw work away, so they need a second press. The first press
changes the button to **Confirm …**, and a second press within four seconds runs the action.
These actions are:

- Merge
- Rebase onto
- Cherry-pick
- Stash Drop
- Restore point Go back and Delete
- Tag Delete
- Abort and Skip in the conflict view

### A rebase does not start over your ignored files

Git replaces an ignored file (`.env`, a local config, a build log) without a word when the new
history has something at the same path, and still says the rebase succeeded. BeagleTerm looks first.
If a file that git does not track is in the way, the rebase does not start, no file is changed, and
the message names the file. Move or rename it, then try again. This covers **Rebase onto**,
`Start-GitRebase` and `Pull-Git -Rebase`. It looks once, before the start: a file made while a
rebase is stopped on a conflict is not covered, and neither is `git rebase` typed at a prompt.

### No time limit on a rebase

A rebase, cherry-pick or merge runs until git is done, however many commits there are. Other git
commands stop after 60 seconds. Fetch, pull and push go on for as long as they get on: they stop when git has written
nothing for 5 minutes, or after 2 hours. A fetch or pull that ends early leaves no partial download behind. `Pull-Git -Rebase` fetches first,
so a remote that does not answer still ends it.

### Conflicts take over

A merge, rebase, cherry-pick or stash pop can stop on conflicts. When it does, the status panel
reloads the merge state, and the conflict view opens in a banner at the top of the panel. From
there you resolve each file (one side, the other, or edited) and then continue or abort.

The two sides are named by where they come from. In a rebase they read **From main** (the branch
your commits are moving onto, with the ones already moved) and **From your commit**, each with the
commit's hash and subject. Git's own words, "ours" and "theirs", mean the opposite there from what
they mean in a merge, so the view does not use them. When no branch, or more than one, is at that
commit, the first side reads **From the new base**.

### Keys

These keys work while the panel or one of its buttons has focus. They never fire inside the
panel's text fields (the commit message, branch name and tag name), so typing there is just
typing. They are also listed in the F1 help under **Git panel**.

| Key | Action |
|---|---|
| `1`–`7` | Changes, Log, Branches, Stash, Tags, Reflog, Restore points |
| `R` | Refresh the status and the open tab |
| `F` / `L` / `P` | Fetch / Pull / Push |
| `A` / `U` | Stage everything / Unstage everything |
| `C` | Go to the commit message |
| `S` | Stash the working tree |
| `B` | New branch |

## See a rebase before you do it

In the status panel's **Branches** tab, **Preview rebase** on a branch opens the **rebase preview**: your
branch as it would be on top of that branch. Once that is another list of commits than you have now, your branch as it is now
stands to the left of it, joined by lines. **Hide** and **Compare with your branch now** (`Shift+B`) switch it off and on. Nothing in the
repository changes until you choose **Apply**: no branch, no file and nothing you staged.

The line at the top says:

- **Conflicts:** none, or how many there are. A commit that conflicts names its files. When the commits after it
  depend on how you resolve it, they say so instead of guessing, and the line says "At least 1".
- **Final files:** which files would differ from what you have committed now.
- **Not committed:** how many changed or untracked files you have. You can [put them into a commit](#put-a-changed-file-into-an-older-commit).
- **Already pushed:** commits a remote already has. After Apply, the next push has to replace them there (git calls that a force push).

### Try out changes in the preview

Choose a commit to change what the rebase would do with it. The result and the conflicts are worked out again
after every change, still without touching the repository.

| Key | Button | What it does |
|-----|--------|--------------|
| `J` / `K` or the arrow keys | | Go to the commit below or above |
| `Alt+J` / `Alt+K` | **Move down** / **Move up** | Change the order. You can also drag a commit in the result |
| `F` | **Fold into the one below** | Make one commit of the two, with the message of the one below |
| `S` | **Fold and join messages** | The same, with both messages. Lines such as `Signed-off-by:` go to the end, each once |
| `Shift+F` | **Fold into…** | Then choose any other commit: click it, or go to it and press `Enter`. That one keeps its place and message |
| `R` | **Edit message** | Write a new message. `Ctrl+Enter` saves it, `Escape` leaves it as it was |
| `U` | **Put into this commit** | Go to the list of changed files, to [put one into this commit](#put-a-changed-file-into-an-older-commit) |
| `X` | **Split…** | [Make two commits of one](#split-a-commit) |
| `M` | **Move to another commit…** | Tick changes of the commit, press `M` again, and choose the commit [they go into](#split-a-commit) |
| `D` | **Drop** | Leave the commit out. It stays in the list of your branch now, crossed out, with **Put back** |
| `Shift+J` / `Shift+K` | `Shift`+click | Select several commits next to each other in the result. The keys and buttons above, and dragging, then act on all of them |
| `A` / `Shift+A` | **Put in the draft** / **Put all folds in the draft** | Go to the first suggested clean-up, or take every suggested fold |
| `Shift+B` | **Compare with your branch now** / **Hide** | Show or hide your branch as it is now, beside the result |
| `Ctrl+Z` / `Ctrl+Shift+Z` | **Undo** / **Redo** | Go back and forward through your changes |

**Suggested clean-up** lists what your commit messages ask for. Nothing happens until you choose **Put in the draft**, and
then it is a change like the others.

- A title that starts with `fixup!`, `squash!` or `amend!` is folded into the commit it names, by title
  or hash, as with `git rebase --autosquash`. `squash!` joins the messages and `amend!` uses the new one. A message you wrote
  in the draft is never replaced.
- A commit and a later one that says "This reverts commit …" are dropped together. Not when it names several
  commits, or says more on that line. Anything else the later one changed goes too, which **Final files**
  shows. These are chosen one by one, never with **Put all folds in the draft**. So is a fold that
  leaves a message out.

To answer a conflict, choose its commit. For each file you see the places where both sides changed the same lines:
**Already in the result** on one side, **From your commit** on the other. Choose **Use this** for each place, edit the
file in the box below them if neither side is right, and choose **Save answer**. Or take one side for the whole file.
Nothing is chosen for you, and the file on disk stays as it is until you choose **Apply**.

- An answer is a change like the others: **Undo** takes it back, and **Ask again** on that commit does so later.
- It counts only for the exact texts you saw. When one of them changes, because of a new order or a newer base, you are
  asked again. Back in the old order, your earlier answer is used again.
- Tick **Remember my answer** to be asked only once: from **Apply** on, the same conflict in the same file of this
  repository is answered that way, in all its worktrees. The commit then says "answered as before", with the date and
  **Change**. To forget it, choose **Change**, take the tick away, answer and apply. The answers are kept on the
  repository's host (`history-drafts.db`, the latest 2000, fewer when they are very long). An answer that the result
  does not use, for example because you dropped its commit, is not remembered. Git's own `rerere` is not used or changed.
- A file that is not plain text, is longer than 256 KB, mixes two kinds of line ends or has lines that look like
  conflict marks (a heading underlined with seven `=` at the conflict, for example) can only be taken whole. The same goes for a file that one side deleted.
- A file that both sides renamed differently, two files renamed to one name, a file where one side has a folder, and a
  file name that is not UTF-8 cannot be answered here yet.

Two keys help you look around. `/` (or **Find**, on longer branches) finds a commit by its message or the start of
its hash; `Enter` goes to the next one and `Escape` closes it. While you hold `B`, the result shows your
branch without your changes.

On a long branch, more than eight commits in a row that you did not change are one line. Click it to see them. The
newest eight commits, conflicts and commits with another branch on them always have their own line.

Every change is also a button in the row of versions above the columns, so you can go back to any of them;
**As it is now** is your branch without changes. To take a folded commit out again, choose it in the list of your branch now.
**Where it started** keeps your commits on the base they have now, for when you only want to tidy them up.

There you are asked less than by `git rebase`. Where git would stop with a conflict, or an earlier conflict is still
open, BeagleTerm first looks whether the oldest commits of your branch are all in the result again, in whatever order.
If so, it uses the files your branch already had at that point instead of asking, and the commit says "no question:
files as in your history now". Where git has no conflict, the result is the one `git rebase` gives, even if that
changes files; the bar then says so. For example, when you swap two
commits that change the same line, only the first of them has a conflict and the final files stay the same. This does not
apply on another base, or above a commit that you dropped.

Commits that are folded together are played in the order they have on your branch, whichever of them you fold into which. So one
of them never undoes a later one's change to the same line, and folding two neighbours is never a conflict between them.

The session server of the repository's host keeps this draft (`history-drafts.db`), one for each branch in each
worktree, so it is still there after a restart. New commits on the branch are added to it, and commits that left
the branch leave it too. When two windows change the same draft, the second one is told and nothing is
overwritten: it shows the first one's version and offers **Use mine instead**. The last 100 changes are kept, fewer when
you wrote very long answers.

A commit whose change is already in the new base is crossed out, because git leaves it out. Type another
branch, tag or commit to put your commits on that instead. The preview needs git 2.38 or newer on the
host. It does not work for a branch with merge commits of its own, or with more than 200 commits.
With git 2.49 or newer one git process does the whole branch; an older git on Windows can need several
seconds for a long branch.

### Split a commit

A commit does two things, or a part of it belongs in another one. Choose the commit and press `X`, or **Split…**. You see
its changes, file by file. Tick what goes into a commit of its own, write its message if you like, and press **Split**. The new
commit comes right before the one it was in. That one keeps its message and everything you did not tick, so
no change can get lost.

- The parts are commits like the others: move, fold, reword or drop them, or split one again. Both columns say "part 1 of 2".
- To move a change to another commit, tick it and press `M`, or **Move to another commit…**, then choose the commit. `M` on a
  commit opens its changes too.
- Changes with an unchanged line between them can be told apart; lines changed directly under each other are one change.
- A new, deleted, renamed or binary file goes as a whole, and so does one that was made executable. A renamed file shows as
  one deleted and one new file: tick both. The same goes for a file that took the place of a folder, or the reverse.
- Taking a change away from the ones it builds on can give a conflict. The preview shows it, as for every other change.
- Another branch on a commit that you split goes to its last part.
- One draft can split off up to 50 parts, with up to 10,000 chosen changes and files. A commit cannot be split here with more than
  16 MB of changes, files of more than 256 MB (before and after counted together), or a file name that is not UTF-8.
- Agents cannot split commits in the plans they propose.

### Put a changed file into an older commit

You fixed something, and the fix belongs in a commit further down. Choose that commit. Under **Not committed**, press
**Put into this commit** beside the file, or press `U` on the commit and then `Enter`. The preview shows the result, with a
conflict if a later commit changed the same lines. **Leave uncommitted** takes the file out again.

To put in only some of its changes, press **Choose changes…**, tick them, and press **Put chosen changes into this commit**
(`Ctrl+Enter`). The rest stays uncommitted, and Apply does not touch the file on disk.

- The preview reads the file as it is on disk and changes nothing. If you save or stage it again before you apply, Apply does
  nothing and shows the new result.
- After **Apply** the file is no longer listed as changed, because your branch has that text now. A file is written only when
  the new base has other changes in it.
- **Go back** makes the change uncommitted again; it is then on disk, but not staged. Only a changed
  executable bit stays staged where the disk cannot hold it, as on Windows. If one of these files has a staged version
  by now that is not on disk, Go back names it and does nothing, because that version would be lost.
- If a filter of the repository leaves out a part of the file when it is committed (`nbstripout`, for example), and the new base
  changes that file too, Apply names it and does nothing: git would write the file without that part. The same goes for `ident`
  keywords that are not up to date on disk. Line ends can change, as
  they do whenever git writes a file.
- Chosen changes count only for the text you chose them from. If the file is saved again, or part of it is committed, none of it
  goes in, and the panel asks you to choose again.
- If the new version also has other changes in a file of which you chose only some, Apply names it and does nothing: git would
  have to write the file while the rest of your work in it is not committed. Commit the rest first, or put the whole file in.
- The chosen changes of a file go into one commit. For another commit, apply first and then choose again.
- If all of such a file is staged and it is marked `assume-unchanged` or `skip-worktree`, git does not say whether the disk has the
  same text. Apply then names it and does nothing.
- If all of a file was staged and you chose only some of its changes, the file is changed but not staged after Apply and after Go back.
- Files that are new, deleted, not text, or whose type or mode changed go in whole. The list says why a file cannot go in: it is staged in part,
  is in conflict, is a submodule or another repository, took the place of a folder, is outside a sparse checkout, or git cannot read it.
- The hooks `pre-commit` and `prepare-commit-msg` do not run. If one of them looks for passwords, look yourself.
- With very many new files, more than git can list in 8 MB, the panel only counts them.
- Other changed and staged files stay as they are.
- On the way, your branch has one more commit for a moment, called "Not committed: …", so that your text is never only in one
  place. If BeagleTerm or git is stopped just then, the preview says so for as long as that commit is the last one, and names the
  command that takes it off: `git reset --soft HEAD~1`. It changes no file, and what was staged stays staged. Of a file with chosen changes only those are staged then; the rest is on disk. In the moments
  before and after, the files can be left staged. The restore point of such an Apply is that commit.
- Only you can do this so far: a plan that an agent proposes has commits only.

### Apply it

**Apply** makes the result real: your branch moves to the new commits. For most tidying up (folding, new messages, a new
order) the files stay as they are now. Then no file on disk, nothing you staged and no uncommitted change is touched.

When files do change, git changes them, with `git checkout --no-overwrite-ignore -B`. BeagleTerm never writes, moves or
puts back a file of yours itself.

- If an uncommitted change, or an untracked or ignored file, is in the way, git refuses and nothing changes. You see
  git's own message. Your changes in other files stay as they are.
- git would bring back a file you deleted without committing that, so Apply stops there too. It also stops when a submodule
  would go, because git can delete that folder with your work in it. A submodule's own folder is never changed: when the new version has another commit of it, Apply names
  it and leaves its folder on the earlier one. Before you update it, look there for commits and ignored files of your own.
- If git moves the branch but cannot write a file, for example without permission, or on Windows because another program has
  it open, the file is named, with git's message.
- On Windows, Apply stops before anything changes when the result has a file name that Windows cannot have (`aux.txt`) or,
  unless `core.longpaths` is on, a path that is too long.
- On a disk that ignores upper and lower case, as on Windows and most Macs, Apply also stops when a file that changes has
  a name like another one (`Readme` and `README`), also one you only staged, because only one of the two can be there.
- If git is killed halfway, for example by a power cut, your branch and your commits are safe, but the folder can hold
  files of both versions. The preview then names those files and the restore point, and shows the git commands that help.
  BeagleTerm does not repair the folder, because your own changes can be among those files.
- As with git itself, a file you save in the very moment git replaces it can be lost. A commit made in that moment is no
  longer on the branch; BeagleTerm names it and shows how to get it back, if the repository keeps a reflog (it does unless
  you switched that off).

- Apply does exactly the result you see, or nothing. When the branch, the new base or the draft has changed in the
  meantime, it says so and shows the new result.
- The commits you had keep a name, a *restore point* (`refs/beagle/restore/…`), so git never cleans them up.
  **Go back to the earlier commits** puts the branch back on them, as long as nothing was committed on top. The button
  goes when you close the panel; the restore point stays, in the **Restore points** tab of the git status panel.
- Each commit keeps its author and date. New commits are signed if `commit.gpgSign` is on. The hooks `pre-rebase`,
  `commit-msg` (for messages you changed) and `post-rewrite` run (`post-rewrite` needs git 2.40).
  Notes go along when `notes.rewriteRef` is set, as with `git rebase`.
- A commit with text or a date that git would change on the way is not rewritten: Apply says so and does nothing.
- **Other branches on these commits** are listed beside Apply, each with a tick box (see [Stacked branches](#stacked-branches)).
- Only you do this, in a BeagleTerm window. The session server refuses a terminal or an agent that asks it to change your
  draft, to apply it, to go back, to settle a proposal or to delete a restore point. That does not stop a program from
  changing the branch in another way, for example by running `git` itself.

#### Stacked branches

Another branch can point at one of the commits that change, for example when each branch is a pull request on top of the
one below. A branch that is ticked moves along, to the new version of its commit. If nothing is left of that commit, it goes
to the nearest one below. The line says when a branch would get commits it does not have now, or lose some.

- Branches below the last commit are ticked. One on the last commit itself is not, because it is often a copy that you made
  to be safe. Tick or untick each one before you apply.
- A branch that is open in another worktree stays, because its files there would no longer fit. The same goes for one that
  is opened while Apply is at work.
- All of them move, or nothing does. If somebody committed to one of them in the meantime, Apply names it and changes
  nothing. Only when files change does git move your branch first and the others right after it. A branch that somebody
  changes in that moment stays, and is named. If git is killed in between, the preview says which branches did not move.
- Each branch gets a restore point of its own. Going back takes the others back too, except those that have moved since.
- Only branches on the commits in the preview move. A branch that starts from one of them and has commits of its own stays
  on the earlier ones.

**Push afterwards.** Apply pushes nothing. When the branch of the same name on the remote differs from yours, the view
offers to push, for as long as your draft has no edits.

- The button says how many commits the push takes off the remote branch, and the list under it names them.
- The remote accepts the push only if its branch is still at the commit you saw
  (`git push --force-with-lease=<branch>:<commit>`). If somebody pushed in the meantime, nothing happens, also when a
  fetch in the background already brought their commits here.
- Commits that BeagleTerm does not know from your branch here (from its reflog), so perhaps somebody else's, are marked,
  and you are asked once more. You are also asked before commits of the project's main branch are replaced, and in a
  shallow clone, where git cannot count what the remote has.
- Tags are not pushed, also with `push.followTags`. A remote with several push addresses is not offered.
- When git fails, the view says whether the remote took the commits, or that it is not certain.
- It goes only to the branch of the same name, never to an upstream with another name. A branch that was not pushed yet
  is not offered here; use **Push** in the git status panel or `git push -u`.
- What the view knows of the remote is from the last fetch.

Apply is grey, with the reason beside it, when a conflict has no answer, or when you are not on a
branch. It works on Linux (WSL and SSH hosts included), Windows and macOS.

### Test each commit

Open **Test each commit** in the preview and give a command, such as `npm test`. BeagleTerm runs it on every commit that your
branch would have, oldest first, before you apply anything. That includes commits that stay as they are. Your files and your branch are not touched.

- **Run once first** is for what the tests need, such as `npm ci`. This window remembers both commands for the repository on that host.
- Each commit on the right says **passed**, **failed**, **could not run**, **no clear result** (it crashed, for example) or **not tested**. Choose one to see when it was tested
  and, when it did not pass, the last lines of its output.
- Beside **Apply** you see how many fail or have no clear result. You can apply all the same.
- After an edit, **Test the rest** runs only the commits that have no result yet. When all have one, **Test again** runs them all.
- You can close the panel during a run. It goes on, and the panel shows it again when you open it.

Where the tests run, and what is kept:

- The commits are tested in a repository of their own under BeagleTerm's data folder. It reads the objects of yours and writes nothing
  into it. It has none of your hooks, remotes or branches, no submodules, and no ignored files such as `.env`.
  The filters of your repository work, such as LFS. An LFS file that you don't have stays the short text that stands for it.
  With git-crypt nothing can be tested: its key is inside your repository's git folder.
- On Windows the command runs in `cmd.exe` and can have 512 characters; use a script for more. When a part of it may fail, end
  that part with `|| exit 0`.
- Ignored files that a test makes there, such as packages and build output, stay for the next commit. Everything else is put back.
- A result belongs to the files and the command. After you reorder commits or change a message, only commits with other files are tested again.
- A command that could not run is not a failed test, and is tried again the next time. When the machine starts nothing at all, the run ends. After **Stop**, no other command starts, and what the stopped one said does not count.
- The folder is removed when you apply the draft, or when the session server starts again. One without a test for a day goes
  the next time a preview loads. The results are in memory, and gone after such a start. With less than 1 GB free, nothing is tested.
- The lifecycle is in [the state page](../states/history-test-run.md).

### For agents

An agent in a BeagleTerm terminal can work out a clean-up with the MCP tool `history_draft`. It gives the tool the whole
plan: which commits to keep, fold, reorder, reword or drop, and its answers to conflicts. It gets back what your preview
shows: the new commits, each conflict with the file's text, and which files would end up different. An empty list of files
means the branch ends with exactly the files it has now. The reply also says which answers were not used.

Nothing is kept and nothing in the repository changes, except that git may download missing files in a partial clone. The
agent's plan never touches your own draft, and your remembered answers are not used for it. The tool calls
`git.history.try` on the session server.

With `history_propose` the agent offers you such a plan, with a title and a reason for each change. The session server
keeps it beside your draft, and the history view shows it as one line, such as "Claude proposes: Tidy up the search work.
9 commits become 3. Final files: the same."

- **Look at it** shows the proposal's result and its reasons. You can't change anything there.
- **Work on from here** puts the plan into your draft as one more version. **Undo** brings your own back. If the proposal
  is for another base, the view moves to that base.
- **Back to mine** returns to your draft, and the proposal stays.
- **Dismiss** deletes the proposal.

To apply a proposal, choose **Work on from here** and then **Apply**, or allow it when the agent asks. An agent can't take
over or dismiss a proposal. A branch has one proposal at a time: a newer one replaces it. When your branch or the base has
changed since, the line says so, and **Look at it** works the plan out again on what is there now. A proposal is no longer
shown once none of its commits is on the branch. The name in the line is that of the terminal the proposal came from.

With `history_apply` the agent asks you to apply its proposal. The question appears in front of you in the window and on the agent's terminal, and holds
what you would allow: the new commits with their whole messages and authors, what is left out, and each conflict answer in
full. Files that end up different are named up to 30 and counted after that; the history view lists them all. The question
also says when commits are already on a remote, which other branches move along and which stay.

- **Allow** applies the result you were shown, once. If anything would now come out differently, nothing is applied. Only
  a `commit-msg` hook of yours can still edit a changed message, as it does when you commit. The commits you had stay in a restore point, so you can go back.
- **Deny**, or no answer within ten minutes, changes nothing. With no window open the agent is told so at once. The question also goes away when the agent stops waiting.
- When the branch or its base has changed since the proposal, nothing is applied and the agent has to propose again. The
  same goes for a proposal that you took over or dismissed while the question was open.
- A result that is too long to show in full is not asked about. You can still apply it from the history view.

With `history_test` the agent asks you to let it run a command, such as `npm test`, on every commit of its proposal. The
question shows the commands in full, the folder, the commits, and which files the agent wrote itself to answer conflicts.
Commits with a result for the same commands are left out, unless the agent asks to test them again. **Allow** counts for one run, in the same separate folder as [your own test](#test-each-commit).
An agent can't start a run without your answer. The command can do whatever a command of yours can, so allow only one
that you would run yourself. While it runs, the history view of that worktree shows it with a **Stop** button, also when your own draft has an open
conflict or you are on another branch. Your own edits don't take commits out of it. When the branch or its base moves before the tests start, nothing runs.
A branch has one run at a time, yours or an agent's.

`history_test_results` reads which commits passed, with the last lines of output of those that did not. It also reads the
results of your own runs, for the same command. Both tools use `git.history.requesttest` and `git.history.testresults` on the session server.

## Panels follow the repository

An open panel refreshes itself when the repository changes, whatever made the change: the panel,
a terminal, an editor or another agent. Each panel watches four directories:

- the worktree root
- `.git` (HEAD, the index, and MERGE_HEAD and its siblings)
- `.git/refs/heads`
- `.git/refs/tags`

Refreshes are paced so they don't pile up:

- A burst of changes, such as a commit, waits 300 ms and then causes one refresh.
- Refreshes run at most once a second and never overlap.
- Changes to `*.lock` files, `objects` and `logs` are ignored.

What a refresh does depends on the panel:

- The status panel re-reads the status, the conflicts and whichever tab is open.
- The graph, blame, bisect and conflict panels re-run the call that produced their contents.

The watches are not recursive. An edit to a file inside a subdirectory shows up once something
under `.git` moves, for example when you stage it. In a linked worktree, `.git` is a file rather
than a directory, so only the worktree root is watched and you refresh by hand with `R`.

## Panels survive a restart

A desktop's layout stores each panel's binding, and never its contents, because the contents
would be out of date by the time anyone saw them again. When the layout is restored, each panel
fetches its contents fresh:

| Panel | Refilled by | Stored arguments |
|---|---|---|
| Status | `git:statusRefresh` | none |
| Bisect | `git:bisect:status` | none |
| Conflicts | `git:mergeState` | none |
| Commit graph | `git:dag` | `count`, `all` |
| Blame | `git:blame` | `path`, `startLine`, `endLine` |
| Rebase preview | `git:historyPreview` | `onto` (nothing when the host picks the main branch) |
| Edit the rebase preview | `git:historyEdit` | `version`, `name`, `steps`, `dropped`, `messages`, `splits`, `branch` |
| List what a commit changes | `git:historyChanges` | `hash` |
| Go to a version of it | `git:historyGoTo` | `version`, `at`, `branch` |
| Apply it | `git:historyApply` | `head`, `ontoHash`, `version`, `onto`, `stack` |
| Go back to a restore point | `git:historyGoBack` | `restorePoint`, `head`, `stack` |
| Test each commit of it | `git:historyTest` | `head`, `ontoHash`, `version`, `onto`, `command`, `first`, `again` |
| Stop the tests | `git:historyTestStop` | `branch` |
| Read their results | `git:historyTestResults` | `command`, `first`, `trees`, `branch` |
| List the restore points | `git:historyRestorePoints` | none |
| Delete a restore point | `git:historyForget` | `restorePoint`, `hash`, `onlyHere` |

A blame object that names no file can't be refilled, so it is not stored. A panel you
disconnected comes back disconnected.

## Functions that return tables

Each of these returns typed objects (rendered as a rich table) or performs the operation and
reports its result.

### History and diffs

| Function | Parameters |
|---|---|
| `Get-GitLog` | `-Count` (25), `-Path`, `-Author`, `-Since`, `-Until`, `-Branch` |
| `Get-GitDiff` | `-Staged`, `-Path`, `-From`, `-To` |
| `Get-GitReflog` | `-Count` (50) |

### Branches and remotes

| Function | Parameters |
|---|---|
| `Get-GitBranch` | `-All` (include remote branches) |
| `New-GitBranch` | `-Name`, `-StartPoint` |
| `Switch-GitBranch` | `-Name` |
| `Remove-GitBranch` | `-Name`, `-Force` |
| `Get-GitRemote` | |
| `Fetch-Git` | `-Remote`, `-Prune` |
| `Pull-Git` | `-Remote`, `-Branch`, `-Rebase` |
| `Push-Git` | `-Remote`, `-Branch`, `-SetUpstream` |

### Staging and committing

| Function | Parameters |
|---|---|
| `Add-GitFile` | `-Path` (one or more; accepts pipeline input) |
| `Remove-GitStaged` | `-Path` (one or more; accepts pipeline input) — unstages |
| `New-GitCommit` | `-Message`, `-Amend` |

```powershell
PS> Get-ChildItem *.md | Add-GitFile
PS> New-GitCommit -Message "docs: refresh"
```

### Stash

| Function | Parameters |
|---|---|
| `Get-GitStash` | |
| `Push-GitStash` | `-Message`, `-IncludeUntracked` |
| `Pop-GitStash` | `-Index` (0) |
| `Apply-GitStash` | `-Index` (0) |
| `Remove-GitStash` | `-Index` |

### Tags

| Function | Parameters |
|---|---|
| `Get-GitTag` | |
| `New-GitTag` | `-Name`, `-Message` (annotated when given), `-Hash` |
| `Remove-GitTag` | `-Name` |

### Merge and rebase

| Function | Parameters |
|---|---|
| `Merge-Git` | `-Branch`, `-NoFf`, `-Squash` |
| `Continue-GitMerge` / `Abort-GitMerge` | |
| `Start-GitRebase` | `-Onto`, `-Interactive` |
| `Continue-GitRebase` / `Skip-GitRebase` / `Abort-GitRebase` | |

## How it fits together

```
 PowerShell (GitFunctions.ps1)            Frontend (src/lib)
 Get-GitStatus, Show-GitDag, ...  ──▶  object with RepoPath + widget kind
                                         │
                                         ▼
                                  widget panel (stores/widget-panels)
                                    GitClient bound to (session, repoPath)
                                         │  git:* message
                                         ▼
 GUI  GitMessageHandler  ──JSON-RPC──▶  daemon GitRpcHandler (git.*)  ──▶  git
```

- **PowerShell objects:** `Resolve-BeagleGitRepoPath` sets each object's `RepoPath` to the
  worktree root.
- **Frontend calls:** every widget call goes through the panel's `GitClient`
  (`stores/git.ts`). It adds `sessionId` and `cwd`, and it does nothing while the panel is
  disconnected.
- **GUI forwarding:** `GitMessageHandler` forwards each `git:*` message to the daemon method
  `git.*` and replies with `<message>:result`. Two messages reply differently:
  `git:commitDetail` replies with `git:commitDetailData`, and every `git:bisect:*` message replies
  with `git:bisect:result`.
- **Daemon checks:** the daemon resolves `cwd` to its worktree root and checks every path and
  ref argument before git runs.
- **Code:** the pure helpers have their own modules and tests:

  | Module | Holds |
  |---|---|
  | `components/widgets/git-ops.ts` | reply parsing, ref-name checks, merge/rebase/cherry-pick outcomes, the two-press confirmation |
  | `components/widgets/git-watch.ts` | auto-refresh |
  | `stores/widget-refill.ts` | restore |
