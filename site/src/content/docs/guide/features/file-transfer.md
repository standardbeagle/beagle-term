---
title: File transfer
description: Upload files and folders to a host by drag and drop or slash command. There is no mounted file share.
---

After this page you can move files to a host and you know the limits. BeagleTerm does not mount a remote file system, offer an SFTP browser, or download directories.

## Upload

| Action | What it does |
| --- | --- |
| Drop files or folders on a directory listing or the terminal | Uploads them to that directory on the session's host. |
| `/upload local-path [remote-path]` | Uploads one file. Capped at 50 MiB. |
| `/sync up local-folder [remote-dir]` | Uploads a folder tree. The default target is the session's working directory. |
| `/download remote-path [local-path]` | Downloads one file. |

`/sync down` is refused with a message that directories cannot be downloaded yet.

## How each transport carries it

The same drop works everywhere because each transport uses its own means:

- **Local:** a file copy.
- **WSL:** a script inside the distro translates the Windows path with `wslpath`, then runs `rsync -a`, or `cp -a` if rsync is absent.
- **SSH workspace:** a gzip tar stream into `tar xzf -` on the connection the session already holds. Nothing extra is installed on Windows.

Files land in a staging directory and are renamed into place, so a cancelled upload leaves no half-written targets. Symbolic links and reparse points in the dropped tree are skipped, not followed, and the completion message reports how many were skipped. Progress and a cancel button appear in the listing.

## Viewing and editing remote files

`/view` shows text, images, media, and PDFs from the host, and `/edit` opens an editor on the host's file. These use the daemon's file operations, which are capped at 50 MB and browse the whole host as the daemon's user.
