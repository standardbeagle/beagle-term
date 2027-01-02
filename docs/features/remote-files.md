---
id: remote-files
title: Remote Files
sidebar_label: Remote Files
sidebar_position: 7
---

# Remote Files

You can view, download and upload files on a WSL or SSH host without leaving the terminal. These
commands work on whichever session the prompt runs on, so in a WSL tab they act on that distro's
files and in an SSH tab they act on that host's. They also work on a local session.

## View a file

```text
/view path/to/file
```

The file opens in a viewer on top of the desktop. Images and PDFs open directly. Video and audio
play from a local media endpoint that supports seeking, so you can jump to any point in a large
file without downloading all of it first. To change a text file instead, use `/edit path/to/file`, which opens it in the editor.

You can also open a file from a directory listing: run `ls` (or `Get-ChildItem`) and use the
View or Edit action on a file row. In the file tree, click or right-click a file (or press
**Shift+F10** or the **Menu** key on it) and choose **View** or **Edit**; they open the same
viewer as `/view` or editor as `/edit`, on the host the tree shows.

## View a file or folder beside the terminal

The viewer opens over the desktop. To keep typing in the terminal while you look at a file, show it
as a panel beside the terminal instead. A video keeps playing while you type.

- **Shift+click** (or middle-click) a file path a program printed. The file opens in a panel next to
  that terminal.
- **Right-click** a file path and choose **Open in panel beside**, or **Open its folder in panel**.
- In the viewer, choose **Open in panel** on a video, image, PDF or folder. A video or audio
  carries on from the moment it was at, still playing if it was playing.

A folder panel lists the folder. Open a file in it (click it, or use its View action) and the file opens in a panel beside the
folder. Each file you open from that folder replaces the one before it, so a folder of videos
does not fill the screen with panels. The folder remembers that panel after you reload the window,
so the next file still opens in it.

A panel is a pane like any terminal: you can resize it, dock it, move it to another desktop or close
it. It stays open when you reload the window. It shows the file again from the same host.
Splitting, unsplitting or docking a panel does not reload it: a PDF stays on its page, a video keeps
playing and a folder keeps its scroll position. Moving it to another desktop opens it again there.

If the terminal a viewer reads through reconnects (its host dropped, or the window reloaded), the
viewer says it is waiting for that host, then reads the file again once the host is back. This is
true of a panel and of the viewer over the desktop.

A video or audio panel has a **Copy time** button. It copies the file name and the time now playing,
for example `take1.mp4 @ 1:23`, so you can paste it into a comment to an agent.

Agents can do the same with `bctl viewer open <path> --panel`.

## Download a file

```text
/download remote-path [local-path]
```

`local-path` is a destination folder. Without it, the file is saved in
`Downloads\beagle-transfers\<host label>\` under your user profile on the machine running
BeagleTerm. If a file with that name already exists, the new file gets a different name; nothing
is overwritten.

Downloads arrive in 4 MiB pieces, and the transfer panel shows progress as each piece lands. There
is no size limit. If a download fails or you cancel it, the partly written file is deleted.

From a directory listing on a remote session, each file row has a **Download** action.

## Download a folder

```text
/sync down remote-dir [local-dir]
```

This copies the whole folder, with everything inside it, from the session's host to this computer.
A relative `remote-dir` is resolved against the session's working directory. Without `local-dir`,
the folder lands in the `Downloads` folder under your user profile, under its own name. If a folder
or file of that name is already there, the new one is called `name (2)`, then `name (3)`, and so on.
An existing folder is never merged into or overwritten.

You can also start a folder download from:

- the **Download** action on a directory row of a listing (`ls`, `Get-ChildItem`), on any session,
  local ones included;
- the file tree: right-click a folder (or press **Shift+F10** or the **Menu** key on it) and choose
  **Download folder**.

The transfer panel shows the bytes and the number of files as they arrive, and a **Cancel** button.
When the download finishes, the panel keeps the entry and offers **Open folder**.

The folder is written to a hidden staging folder next to its destination and renamed into place
only when all of it has arrived. A failed or cancelled download deletes the staging folder, so
nothing half-written is left behind.

| Session | How the folder is copied |
| --- | --- |
| Local | Copied directly. |
| WSL | A script inside the distro writes it to the Windows disk through `/mnt`, with `rsync -a`, or `cp -a` if the distro has no `rsync`. |
| SSH | `tar czf -` on the host, streamed over the connection the session already holds and unpacked here. |

**Symbolic links.** On a local or WSL session, a link inside the folder is copied as a link, with
the same target; it is never followed. On Windows, creating a link needs Developer Mode; a link
Windows refuses to create is skipped and listed. On an SSH session, links are never created on this
computer. They are skipped, and the completion summary lists how many there were. Hard links to a
file inside the folder become copies of it.

**Free space and safety.** A folder has no size limit. Before anything is copied, the host reports how
big the folder is, and the download is refused if this computer does not have enough free space for
it. The free space is checked again while the files arrive.
An SSH archive is unpacked without trusting it: an entry with an absolute path or `..`, or one that
would land outside the download folder, stops the download and nothing is kept. Devices, pipes, and
names that Windows cannot store (such as `a:b` or `CON`) are skipped and listed.

## Save to this computer

The file viewer and the editor each have a **Save to computer** button. It saves a copy of the file
in the `Downloads` folder under your user profile on the machine running BeagleTerm, under the
file's own name (`name (1).ext` if that name is taken), and a notice says where. There is no size limit: the
file is written as it arrives, and the progress shows in the transfers list, where you can cancel it.

In the editor, if you have unsaved changes, the button asks which one to save: **Your edits** (the
text as it is on screen) or **The file on disk** (without your edits). Neither choice changes the
file on the host.

## Links in a terminal

Right-click a web address, an OSC 8 link, or a file path a program printed (with or without
`:line`) to see what you can do with it.

- **Web address:** open it in the BeagleTerm browser or in the system browser, or copy it.
- **File path:** open it in the viewer, in a panel beside the terminal, or in the editor; open its
  folder in a panel; save it to this computer, copy it, insert it at the prompt, or show it in the
  file tree.

With the keyboard, press **Shift+F10**, the **Menu** key, or **Ctrl+Shift+L** in a terminal. A list
of the links on screen appears; choose one to get its menu. On a touch screen with no mouse, each
terminal has a **⋯** button that opens the same list.

The phone app offers the same menu: tap **Links** above a terminal, or press and hold a link. On a
phone, a file path offers **Download to this phone** instead of the viewer and the editor.

## Upload files and folders

```text
/upload local-path [remote-path]
/sync up local-folder [remote-dir]
```

Without `remote-path` or `remote-dir`, the upload goes to the session's current working directory.

Run `/upload` with no path to choose files in the system file dialog, or `/sync up` with no path to
choose folders. Other ways to start an upload:

- Drag files or folders from your file manager onto a directory listing. They go to the directory
  that listing shows, not to wherever the shell has since moved.
- Drag a folder onto a console. It goes to the session's current working directory, with the files dropped beside it.
- Use the **Upload files** and **Upload folder** buttons on a remote directory listing.
- Drag files or folders from your file manager onto the file tree, on any connected host or on this
  computer: over a folder (it is marked) they go into it, over a file they go beside it, and
  elsewhere they go into the folder the tree shows. Folders merge and files of the same name are
  replaced, as with a drop on a listing.
- Right-click a folder in the file tree when it shows a WSL or SSH host and choose **Upload files…**
  or **Upload folder…** to open the system file picker and copy into that folder.

Files without a folder, dropped on a terminal, a chat or a console, are attached instead: they go to its host, and their paths are put
in its input. In a split, the pane you drop on gets them.

The console you started an upload from says how it ended. A listing you uploaded from shows the new files, unless its shell stays busy
with a command for more than about a minute. It does not run its command again, so other changes in the directory appear only when
you list it again.

If `remote-path` is a folder, or ends in `/`, the file keeps its name in it. A file that is already
there is replaced only when the whole new one has arrived, and keeps its permissions. If the
connection drops during `/upload local-path`, BeagleTerm waits about two minutes for it and goes on
where it stopped. BeagleTerm on the host must be up to date for this command.

Files and folders you drop are sent by the window, so it does not matter where they lie. The computer they go to holds them twice
for a moment. Nothing is written if a name can't be used there or if a link is in the way. A file with the same name is replaced only when the
whole new one is there. If you cancel in the middle, the files that have arrived stay. Files that can be run lose that mark: use `/sync up`
to keep it.

No transfer has a size limit, but a folder sent to a WSL distro with `/sync up` or the button may take 30 minutes at most. A folder sent with `/sync up` or the **Upload folder** button is copied as a tree:

| Session | How the folder is copied |
| --- | --- |
| Local | Copied directly. |
| WSL | A script inside the distro reads it through `/mnt` and copies with `rsync -a`, or `cp -a` if the distro has no `rsync`. |
| SSH | Sent as a compressed tar stream over the connection the session already holds. |

## Paths with spaces

Put a path with spaces in quotes, or put a backslash before each space:

```text
/upload "C:\Users\me\My Files\report.pdf"
/download /tmp/my\ file.txt
```

A backslash anywhere else is kept as written, so Windows paths work as typed. If a quote is never
closed, the command is rejected rather than guessed at.

## When a download fails

No download has a size limit. What stops one is a disk without enough free space (some is always
left for the system), a file that changed on the host while it was read, a lost connection, or you.

A failed download shows the file name, the error message (or "Transfer failed") and a **Retry**
button; the partly written file is removed. A failed folder download says why (the folder was not
found, there is not enough free space, some files could not be read on the host) and also has a
**Retry** button; its staging folder is removed.
