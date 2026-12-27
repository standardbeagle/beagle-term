---
title: File transfer
description: Upload files and folders to a host, and download files and whole folders from it, by drag and drop, listing actions or slash command. There is no mounted file share.
---

After this page you can move files and folders to and from a host and you know the limits. BeagleTerm does not mount a remote file system or offer an SFTP browser.

## Upload

| Action | What it does |
| --- | --- |
| Drop files or folders on a directory listing or the terminal | Uploads them to that directory on the session's host. |
| `/upload local-path [remote-path]` | Uploads one file of any size. The default target is the session's working directory. |
| `/sync up local-folder [remote-dir]` | Uploads a folder tree. The default target is the session's working directory. |
| `/download remote-path [local-path]` | Downloads one file. |
| `/sync down remote-dir [local-dir]` | Downloads a whole folder, recursively. The default destination is your `Downloads` folder. |

## Download a folder

Use `/sync down`, the **Download** action on a directory row of a listing, or **Download folder** in the file tree's right-click menu. The folder lands in `Downloads\<name>`; if that name is taken it becomes `<name> (2)`, `<name> (3)` and so on. An existing folder is never merged into or overwritten. When it finishes, the transfer panel offers **Open folder**.

The folder is staged in a hidden folder beside its destination and renamed into place only when it is complete, so a failed or cancelled download leaves nothing behind. A folder download has no size limit and no limit on the number of entries. BeagleTerm checks the free space on this computer before and during the download, and stops when less than 256 MB would stay free.

- **Local:** a recursive copy. Symbolic links stay links.
- **WSL:** a script inside the distro copies onto the Windows disk with `rsync -a`, or `cp -a` if rsync is absent. Symbolic links stay links.
- **SSH workspace:** `tar czf -` on the host, streamed over the session's connection and unpacked here. Entries with absolute paths or `..`, or that would land outside the folder, stop the download. Symbolic links, devices and names Windows cannot store are skipped and listed in the completion summary.

## How each transport carries an upload

The same drop works everywhere because each transport uses its own means:

- **Local:** a file copy.
- **WSL:** a script inside the distro translates the Windows path with `wslpath`, then runs `rsync -a`, or `cp -a` if rsync is absent.
- **SSH workspace:** a gzip tar stream into `tar xzf -` on the connection the session already holds. Nothing extra is installed on Windows.

Files land in a staging directory and are renamed into place, so a cancelled upload leaves no half-written targets. Symbolic links and reparse points in the dropped tree are skipped, not followed, and the completion message reports how many were skipped. Progress and a cancel button appear in the listing.

## Viewing and editing remote files

`/view` shows text, images, audio, video, and PDFs from the host, and `/edit` opens an editor on the host's file. These use the daemon's file operations, which browse the whole host as the daemon's user. `/view` shows images, audio, video, and PDFs of any size because it reads them in parts, and shows the first 2 MiB of a text file. `/edit` and whole-file reads and writes through the session server are capped at 50 MiB per file.
