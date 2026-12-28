---
paths:
  - "src/BeagleTerm/Pty/Transport/TreeUpload.cs"
  - "src/BeagleTerm/App/Handlers/TransferMessageHandler.cs"
  - "src/BeagleTerm/App/Transfers/**"
  - "src/BeagleTerm.Frontend/src/lib/components/ObjectTable.svelte"
---

# Dropped files and transfers

**Dropped files and folders go to the host by the transport's own means.** A drop on a directory
listing (`ObjectTable`, the `Get-ChildItem` widget) or on the terminal sends `transfer:uploadTree`
with the real OS paths WebView2 attaches to dropped items — folders included, as ONE path each; a
browser cannot give real paths for a folder's children, and it does not need to, the host walks
it. `TransferMessageHandler` resolves the session's `ISessionContext` and calls `UploadTreeAsync`;
each bridge implements `ITreeUploader` (`Pty/Transport/TreeUpload.cs`) in the way its host is
reachable: `LocalSessionBridge` copies; `WslConnection` runs a script INSIDE the distro that
translates the Windows path with the distro's own `wslpath` and then `rsync -a` (or `cp -a` when
the distro has no rsync), because the distro can read the Windows filesystem through `/mnt` and
nothing has to cross the bridge but the script; `WorkspaceConnection` streams a gzip tar of the
tree (`TarTreeStreamer`, `System.Formats.Tar`) into `tar xzf -` on the SSH connection the session
already holds — one channel, compressed, no temp files, nothing to install on Windows (rsync is
not there by default; tar is on every host this app deploys to). The handler never names a
transport and never branches on one; the listing pins its directory from its own rows (the parent
of a `Get-ChildItem` row is the listed directory), not from the session's live cwd, which may have
moved on. `transfer:started`'s payload carries both `fileName`/`filename` and
`operation`/`direction`: the store read one spelling and the handler wrote the other, so every
transfer rendered nameless until both were accepted.
