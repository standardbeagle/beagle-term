/** Files that are pasted into or dropped on a chat or a question: spread `on` on its element. */
import { claimDrop, droppedFiles } from './host-file-transfer';
import { filesBesideText, pastedFiles } from './terminal-image-paste';

export interface FileIntake {
  /** Whether it takes files now. While it does not, a paste and a drop are left to whatever else handles them. */
  takes(): boolean;
  attach(files: readonly File[], folders: number): void;
  /** Files that lay beside a pasted text. */
  offer(files: readonly File[]): void;
}

export function createFileIntake(to: FileIntake) {
  let dropping = $state(false);
  const carriesFiles = (e: DragEvent) => to.takes() && !!e.dataTransfer?.types.includes('Files');

  function over(event: DragEvent) {
    if (!carriesFiles(event)) return;
    event.preventDefault();
    event.dataTransfer!.dropEffect = 'copy';
    dropping = true;
  }

  return {
    /** Files are being dragged over it. */
    get dropping(): boolean {
      return dropping;
    },
    on: {
      onpaste(event: ClipboardEvent) {
        if (!to.takes()) return;
        const files = pastedFiles(event.clipboardData);
        if (files.length) {
          event.preventDefault();
          to.attach(files, 0);
        } else if (event.target instanceof HTMLTextAreaElement || event.target instanceof HTMLInputElement) {
          to.offer(filesBesideText(event.clipboardData));
        }
      },
      ondragenter: over,
      ondragover: over,
      ondragleave(event: DragEvent) {
        const el = event.currentTarget as Node | null;
        if (!(event.relatedTarget instanceof Node && el?.contains(event.relatedTarget))) dropping = false;
      },
      ondrop(event: DragEvent) {
        dropping = false;
        if (!carriesFiles(event)) return;
        event.preventDefault();
        claimDrop(event);
        const { files, folders } = droppedFiles(event.dataTransfer);
        if (files.length || folders) to.attach(files, folders);
      }
    }
  };
}
