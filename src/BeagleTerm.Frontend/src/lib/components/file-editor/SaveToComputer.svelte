<script lang="ts">
  import { bufferFileName, saveToComputer } from '$lib/utils/save-local';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import ContextMenu, { type ContextMenuItem } from '../ContextMenu.svelte';

  interface Props {
    path: string;
    sessionId?: string | null;
    hasChanges: boolean;
    disabled: boolean;
    /** The buffer as it is on screen. */
    text: () => string;
    onOwnerGone: () => void;
  }

  let { path, sessionId, hasChanges, disabled, text, onOwnerGone }: Props = $props();

  /*
   * "Save to computer": a copy in this computer's Downloads folder (files:saveLocal). With unsaved edits there are two
   * different things to save, and the menu names which: the buffer as it is on screen, or the file as it is on disk.
   * With none they are the same, and the button saves at once.
   */
  let saveLocalMenu = $state<{ x: number; y: number } | null>(null);
  async function saveLocal(which: 'buffer' | 'disk') {
    saveLocalMenu = null;
    if (which === 'disk' && !sessionId) {
      onOwnerGone();
      return;
    }
    const where = which === 'buffer'
      ? await saveToComputer({ text: text(), name: bufferFileName(path) }, sessionId)
      : await saveToComputer({ path }, sessionId);
    if (where) {
      notificationStore.showToast(which === 'buffer' ? 'Saved your edits to this computer' : 'Saved the file on disk to this computer',
        where, 'success');
    }
  }
  function saveLocalClicked(event: MouseEvent) {
    if (!hasChanges) { void saveLocal('disk'); return; }
    const r = (event.currentTarget as HTMLElement).getBoundingClientRect();
    saveLocalMenu = { x: r.left, y: r.bottom };
  }
  const saveLocalItems: ContextMenuItem[] = [
    { label: 'Your edits (as on screen, unsaved)', testId: 'editor-save-local-buffer', action: () => { void saveLocal('buffer'); } },
    { label: 'The file on disk (without your edits)', testId: 'editor-save-local-disk', action: () => { void saveLocal('disk'); } }
  ];
</script>

<button
  type="button"
  class="editor-btn"
  data-testid="editor-save-local"
  onclick={saveLocalClicked}
  {disabled}
  aria-haspopup={hasChanges ? 'menu' : undefined}
  title={hasChanges ? 'Save a copy to this computer: your edits, or the file on disk' : "Save a copy of this file to this computer's Downloads folder"}
>
  Save to computer{hasChanges ? ' ▾' : ''}
</button>
{#if saveLocalMenu}
  <ContextMenu items={saveLocalItems} x={saveLocalMenu.x} y={saveLocalMenu.y} label="Save to this computer"
    onClose={() => (saveLocalMenu = null)} />
{/if}

<style>
  /* As the editor's other buttons (FileEditor.svelte). */
  .editor-btn {
    padding: 4px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }
</style>
