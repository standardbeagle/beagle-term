/**
 * Which viewer panel each folder panel opens its files in (viewer-panels.ts `openFromFolder`).
 *
 * A folder panel opens every file clicked in it in ONE panel beside it, so stepping through a folder
 * of videos does not pile up panes. That link used to live only in memory, so after a reload the next
 * click opened a second panel beside the first. It is recorded on the desktop now, as a desktop
 * attachment owned by the folder panel (kind `viewer-folder-file`, payload `{ folder, file }`) — a
 * binding over two viewer processes, nothing to verify — and read back on restore.
 *
 * Kept apart from viewer-panels.ts so the restore pipeline can read it without importing the desktop
 * store (which imports the restore pipeline).
 */
import { send } from './messages';
import { sendLayoutCommand } from './layout-commands';

/** The desktop attachment kind that remembers a folder panel's file panel. */
export const FOLDER_FILE_KIND = 'viewer-folder-file';

/** The attachment id for a folder panel's file panel: one per folder panel. */
export function folderFileAttachmentId(folderPanelId: string): string {
  return `${FOLDER_FILE_KIND}:${folderPanelId}`;
}

export interface FolderLinkWriter {
  record(desktopId: string, folderPanelId: string, filePanelId: string): void;
  forget(folderPanelId: string): void;
}

export function createViewerFolderLinks(writer: FolderLinkWriter) {
  const fileOf = new Map<string, string>();

  return {
    /** The panel `folderPanelId` opens its files in, if it has one. */
    fileOf(folderPanelId: string): string | undefined {
      return fileOf.get(folderPanelId);
    },

    /** Records that `folderPanelId` opens its files in `filePanelId`. Writes only on a change. */
    set(desktopId: string, folderPanelId: string, filePanelId: string): void {
      if (!filePanelId || filePanelId === folderPanelId || fileOf.get(folderPanelId) === filePanelId) return;
      fileOf.set(folderPanelId, filePanelId);
      writer.record(desktopId, folderPanelId, filePanelId);
    },

    /**
     * A desktop's recorded links, from its restored attachments. A link whose folder or file panel
     * did not come back is forgotten (on the desktop too): the next click opens a panel afresh, as it
     * would have with nothing recorded.
     */
    restore(
      _desktopId: string,
      attachments: ReadonlyArray<{ kind: string; payload?: unknown }>,
      processes: ReadonlyArray<{ id: string; type: string }>
    ): void {
      const viewers = new Set(processes.filter((p) => p.type === 'viewer').map((p) => p.id));
      for (const a of attachments) {
        if (a.kind !== FOLDER_FILE_KIND || !a.payload || typeof a.payload !== 'object') continue;
        const { folder, file } = a.payload as Record<string, unknown>;
        if (typeof folder !== 'string' || !folder) continue;
        if (typeof file === 'string' && file && file !== folder && viewers.has(folder) && viewers.has(file)) {
          fileOf.set(folder, file);
        } else {
          fileOf.delete(folder);
          writer.forget(folder);
        }
      }
    }
  };
}

export const viewerFolderLinks = createViewerFolderLinks({
  record: (desktopId, folderPanelId, filePanelId) =>
    // A binding, not a session: owned by the folder panel, re-read on restore, never verified.
    sendLayoutCommand('desktop:recordAttachment', {
      desktopId, id: folderFileAttachmentId(folderPanelId), kind: FOLDER_FILE_KIND, command: null,
      ownerProcessId: folderPanelId, sourceKind: null, sourceUri: null,
      payload: { folder: folderPanelId, file: filePanelId }
    }),
  forget: (folderPanelId) => send('desktop:forgetAttachment', { id: folderFileAttachmentId(folderPanelId) })
});
