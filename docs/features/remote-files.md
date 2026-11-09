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
View or Edit action on a file row.

## Download a file

```text
/download remote-path [local-path]
```

Without `local-path`, the file is saved in `Downloads\beagle-transfers` under your user profile on
the machine running BeagleTerm. If a file with that name already exists, the new file gets a
different name; nothing is overwritten.

Downloads arrive in 4 MiB pieces, and the transfer panel shows progress as each piece lands. There
is no size limit. If a download fails or you cancel it, the partly written file is deleted.

From a directory listing on a remote session, each file row has a **Download** action.
Downloading a whole directory is not available yet; `/sync down` says so.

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
- Drag them onto the terminal. They go to the session's current working directory.
- Use the **Upload files** and **Upload folder** buttons on a remote directory listing.

A single file is limited to 50 MiB. A folder has no total limit, because it is copied as a tree
rather than read into memory:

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

A failed download shows "Could not download the file" with a **Retry** button, and the partly
written file is removed.
