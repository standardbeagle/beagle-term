/**
 * A folder opened in the viewer is shown as the file listing a terminal's `ls` draws
 * (FileListing). The rows come from the host's own directory listing (`filetree:list`, the same
 * capability the file tree uses) rather than from a command typed into the user's session, so
 * opening a folder leaves their timeline and runspace alone. Each entry becomes a ps-bash
 * `fileEntry` row — one of the two shapes `toFileEntry` reads — with View/Edit actions on files,
 * so a click opens that file in the viewer, and directories expand on the same host.
 */
import { compareNames } from '$lib/utils/formats.svelte';
import type { ObjectActionDef, ObjectData } from '$lib/types';
import type { FileTreeEntry } from '$lib/stores/filetree.svelte';

const FILE_ACTIONS: ObjectActionDef[] = [
  { icon: 'eye', label: 'View', title: 'Open in the viewer', actionType: 'view', value: '{FullPath}' },
  { icon: 'pencil', label: 'Edit', title: 'Open in the editor', actionType: 'edit', value: '{FullPath}' }
];

/** Rows for `FileListing`, directories first, then by name, as `ls --group-directories-first`. */
export function directoryObjects(entries: readonly FileTreeEntry[]): ObjectData[] {
  const sorted = [...entries].sort((a, b) =>
    Number(b.kind === 'dir') - Number(a.kind === 'dir') || compareNames(a.name, b.name));
  return sorted.map((e) => {
    const isDir = e.kind === 'dir';
    return {
      id: `dir-entry:${e.path}`,
      typeName: 'PsBash.FileEntry',
      displayName: e.name,
      kind: 'fileEntry',
      path: e.path,
      isExpandable: isDir,
      properties: {
        Name: e.name,
        FullPath: e.path,
        IsDirectory: isDir,
        ...(isDir ? {} : { SizeBytes: e.size }),
        LastModified: e.mtime,
        // A link is described by its target (the host followed it): it keeps the target's size,
        // type and date, and carries only a link flag. `LinkFollowed` tells `toFileEntry` the row is
        // the target's, so it is coloured as a video, not as a link; a broken one says so.
        ...(e.link || e.kind === 'symlink' ? { LinkType: 'SymbolicLink' } : {}),
        ...(e.link && !e.broken && e.kind !== 'symlink' ? { LinkFollowed: true } : {}),
        ...(e.broken ? { LinkBroken: true } : {}),
        ...(e.linkTarget ? { LinkTarget: e.linkTarget } : {})
      },
      ...(isDir || e.broken ? {} : { actions: FILE_ACTIONS })
    } as ObjectData;
  });
}
