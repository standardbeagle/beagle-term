---
title: File transfer
description: Copy files and folders to and from local, WSL, and SSH hosts by drag and drop, listing actions, or slash commands, and view or edit remote files in place.
---

Say `site-assets`, a folder with nested folders, is on your desktop and needs to be on `demo@build-server` over SSH. Normally you'd dig through shell history for `scp -r` or open a transfer app. In BeagleTerm, that server's directory listing is already on screen, so you can drop `site-assets` right onto it.

You can copy files and folders both ways between your computer and local, WSL, or SSH hosts, and open or edit remote files in place—with no mounted drive or SFTP browser.

## Put files on a host

![A folder dragged from the desktop onto a build-server file listing, and a folder downloaded as "public (2)"](film:drop-folder)

**Uploads merge into folders and replace files of the same name without asking.**

To copy `site-assets` to `demo@build-server`:

1. Connect with `/workspace demo@build-server` (see [Remoting](../../features/remoting/)) and run `ls` there; BeagleTerm shows it as a table with rows you can drop on, the **directory listing**.
2. Drag `site-assets` from your computer onto that listing.

BeagleTerm copies `site-assets` and its nested folders into that directory. Open `site-assets` in the listing, and its files and folders are there.

A drop holds at most 1,000,000 files and folders. Dropped files lose their executable mark, so run `chmod +x` on any scripts afterwards. The host also needs room for a second copy while the drop unpacks.

Each upload method works like this:

| Way to upload | Result |
| --- | --- |
| Drop anything on a directory listing | Copies the dropped items into the folder shown (local, WSL, or SSH). |
| Drop a folder on the **console** (the command bar and its output) | Copies the folder and any files dropped with it into the current folder. |
| Drop only files on a console, a program running in a **terminal** (such as `vim`), or a coding agent's **chat** (`/claude`, `/acp`) | Attaches them. BeagleTerm keeps a copy in a folder of its own on the host and types that path for you, so a command or agent can use it. |
| Drop a folder on a program's terminal | BeagleTerm refuses the drop; run `/sync up` in a console instead. |
| **⬆ Upload files** / **⬆ Upload folder** | Opens a picker in WSL and SSH listings and copies what you choose into the listed folder, the same way as `/sync up` below. |
| `/upload [local-path] [remote-path]` | Uploads one file of any size to the current folder, or to `remote-path` when you give one. With no arguments, opens a multi-file picker and copies the files you choose to the current folder. |
| `/sync up [local-folder] [remote-dir]` | Uploads a folder tree (such as `/sync up "C:\Users\demo\Desktop\site-assets"`) to the current folder, or to `remote-dir` when you give one. With no arguments, opens a folder picker. |

Dropping elsewhere tells you to drop on a terminal, a chat, or a console.

In the sidebar's file tree, you can also drop files or folders over a folder (it's marked) to copy into it, over a file to copy beside it, or anywhere else in the tree to copy into the folder it shows—on this computer or any connected WSL or SSH host. When the tree shows a WSL or SSH host, right-click a folder for **Upload files…** or **Upload folder…** to open the file picker and copy into that folder.

More about `/upload`:

- With a file path, `/upload` makes missing parent folders, replaces a file of the same name, and keeps its permissions.
- A `remote-path` that is a folder or ends in `/` keeps the file's name; anything else is the new name.
- A path on your own computer in `/upload` or `/sync up` must be a full path: `~` isn't expanded, and relative paths aren't looked up in the console's folder.
- Paths can't contain `..`. Put paths with spaces in quotes (or escape spaces with `\ `), and put paths containing `'` in double quotes.
- Without arguments, `/upload` works like `/sync up`, including when you cancel or lose the connection.

## Bring files back

To pull `site-assets` back from `demo@build-server`, click **Download** on its row in a directory listing. WSL and SSH file rows have **Download** too; a local file's row has no **Download**, because it's already on this computer. Downloads never merge or overwrite: if `site-assets` already exists in `Downloads`, the new one becomes `site-assets (2)`, while duplicate files become `<name> (1).ext`, `<name> (2).ext`.

Other ways to download:

- **File tree and viewers:** Right-click in the sidebar for **Download folder** or **Download file**. In a viewer or editor, **Save to computer** saves to `Downloads`, while **Download** on a non-previewable file saves to `Downloads/beagle-transfers/<host>` (the default folder for `/download`).
- **`/sync down remote-dir [local-dir]`:** Downloads a folder recursively (like `/sync down site-assets`) into `Downloads` under its own name by default, resolving `..` first.
- **`/download remote-path [local-path]`:** Downloads one file to a local folder—by default `Downloads/beagle-transfers/<host>`. It refuses folders and rejects `..`.

Downloads stage in a hidden temporary file or sibling folder and rename into place when complete, so nothing half-finished is left behind. There's one exception: if a folder arrived complete but couldn't be renamed, BeagleTerm keeps it and says where. Folder downloads have no size or entry limit, though BeagleTerm checks local free space before and during transfer and stops if less than 256 MB would stay free.

## While a transfer runs

Active transfers appear in the **Transfers** panel at the bottom right with progress and an estimate of the time left; a download started from a row also shows under that row. Finished file transfers clear automatically, while finished folder downloads stay so you can click **Open folder**.

Running transfers have **Cancel**, and failed or canceled ones have **Retry**. No file is ever half-written; what stays after a cancel depends on how you sent it:

- After a drop, files already in place stay (canceling after unpacking starts warns you).
- `/sync up`, the upload buttons, and the `/upload` picker depend on the host: over SSH, or on WSL without `rsync`, everything is put in place at the end, so canceling before that leaves the host as it was; on this computer, or on WSL with `rsync`, files already copied stay.

In either case, **Retry** replaces what's there. If the connection drops, `/upload` (with a file path) and drops wait about 2 minutes and resume automatically; `/sync up` over SSH fails after 2 minutes of silence.

## Messages you might see

- `That is a folder; use /sync up <folder> to upload a directory tree` — `/upload` handles one file, so run `/sync up` with that folder instead.
- `That is a file, not a folder; use /download for a single file` — `/sync down` handles a folder, so run `/download` with that file instead.
- `File upload needs a connected session` — connect to a host first (with `/workspace` or `/wsl`), then try the upload again.
- `Not enough disk space on this host` — free some space on the host, then click **Retry**.
- `Not enough free space on this computer` — free some space, or give another local folder; 256 MB is always kept free.

## What each host needs

Drag-and-drop, `/upload` with a file path, and `/download` always use the host's **session server**—the background program on the host that owns your sessions. If it's too old, BeagleTerm asks **Upgrade the session server?** when you connect; press **Upgrade now**. `/sync up`, `/upload` without arguments, upload buttons, and folder downloads use tools on the host instead:

| Host | What it needs |
| --- | --- |
| **Local** | BeagleTerm copies files directly, so you don't need any extra tools. |
| **WSL** | WSL needs `wslpath`, and uses `rsync` when it's available (falling back to `cp`). WSL `/sync up` and upload buttons cap at 30 minutes; a drop doesn't have that limit. |
| **SSH** (`demo@build-server`) | There's nothing to install on your computer. On the host, `/sync up` and upload buttons need `sh`, `tar`, `gzip`, `mktemp`, and `find`, while folder downloads need `tar`, `du`, and `sh`. |

## Symbolic links

On WSL, `/sync up` copies symbolic links as links, with or without `rsync`. A drop and `/sync up` over SSH never write through a linked folder on the host; if a link stands where a folder should go, they stop and say so.

Local and WSL folder downloads keep symbolic links. On Windows that needs Developer Mode, otherwise they're skipped and listed under **Not copied:** in **Transfers**. SSH folder downloads skip symbolic links (along with device files and names Windows can't store) and list them under **Not copied:**. An item in the downloaded folder whose own path is absolute or contains `..` stops the download; symbolic links themselves are only skipped.

## View and edit remote files

To check a log, inspect an image, or edit a config on `demo@build-server` without downloading it, run `/view` (such as `/view logs/app.log`) or `/edit` (such as `/edit config/site.json`). `/view` opens text, Markdown, HTML, images, audio, video, and PDFs, and `/edit` edits the file on the host. You can also click or right-click a file in the file tree (or press Shift+F10 or the Menu key) and choose **View** or **Edit** to open the same viewer or editor on the host the tree shows.

**Both use the session server's file operations, which browse the whole host as the session server's user—they can open whatever your account can open there.**

In `/view`, images, audio, video, and PDFs have no size limit because they're read in chunks. Plain text shows the first 2 MiB, Markdown previews up to 5 MiB, and self-contained HTML loads up to 16 MiB. `/edit` and whole-file reads or writes cap at 50 MiB per file.
