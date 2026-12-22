<!--
  Create / read / update / delete for any list of things a Settings page owns (secrets, imported
  colour schemes, …), with one behaviour everywhere (docs/design/settings/UX.md):

  - The primary "Add" sits at the top of the list, where the eye starts; the new-item editor opens
    right under it. Editing opens IN PLACE of the row being edited, never at the bottom of the page.
  - One editor at a time. Opening another, Cancel, Escape, closing Settings or switching category
    with changes typed asks first (`unsaved`); without changes they just close.
  - Validation: format problems show as you type; "required" problems wait for the first Save, so
    an empty form does not open covered in red. Save is never silently disabled for an invalid
    form: it explains what to fix and moves focus to the first field that needs it.
  - The server's refusal is shown in the editor, next to Save, and the editor stays open.
  - Delete asks in place, names the item, says what cannot be undone and puts focus on the safe
    choice. A list that can restore an item (`undoRemove`) deletes at once and offers Undo instead.
  - Search appears once the list is long enough to need it.
  - Results ("Saved OPENAI_API_KEY") are announced to screen readers; focus goes back to where the
    user was.
  - A row that shows its own controls (`rowActions`) is handed Edit and Remove to place where it wants; the
    editor, the confirmation and the focus rules stay the list's. A list in sections names each (`groupOf`).
  - A list whose order means something (`reorder`) is reordered by dragging a row's handle, or from the
    keyboard with the row's Move up / Move down buttons or Alt+↑ / Alt+↓ anywhere in the row. Focus stays
    on the moved item and the new place is read out. Not while the list is filtered or an editor is open.
-->
<script module lang="ts">
/** What a row that places its own controls calls. */
export interface RowActions {
  edit: (event: MouseEvent) => void;
  remove: (event: MouseEvent) => void;
}


</script>

<script lang="ts" generics="T, D extends object">
  import { onDestroy, tick, type Snippet } from 'svelte';
  import { unsaved } from './unsaved.svelte';

  type EditMode = 'create' | 'edit';
  interface ValidateContext<T> {
    mode: EditMode;
    item: T | null;
    /** True once Save was pressed: report "required" problems only then. */
    submitted: boolean;
  }
  interface EditorContext<T, D> {
    draft: D;
    errors: Record<string, string>;
    mode: EditMode;
    item: T | null;
  }

  interface Props {
    items: readonly T[];
    getKey: (item: T) => string;
    /** How one item is named in the UI: "secret", "colour scheme". */
    noun: string;
    nounPlural?: string;
    /** The item's own name, for prompts and announcements. */
    itemLabel: (item: T) => string;
    /** Text the search box matches; no search without it. */
    searchText?: (item: T) => string;
    /** Show the search box from this many items. */
    searchThreshold?: number;
    /** What an empty list says (and why you would add something). */
    empty: string | Snippet;
    createDraft?: () => D;
    editDraft?: (item: T) => D;
    validate?: (draft: D, ctx: ValidateContext<T>) => Record<string, string>;
    /** Persist the draft (the live object: clear anything sensitive in it on failure). Resolve to
        an error message for the user, or null on success. */
    save?: (draft: D, mode: EditMode, item: T | null) => Promise<string | null>;
    remove?: (item: T) => Promise<string | null>;
    /** What deleting loses, said in the confirmation ("The value is erased."). */
    removeWarning?: (item: T) => string;
    /** What a successful save says, shown under the toolbar until the next edit and read out — for a
        save whose effect is not obvious ("Saved — value unchanged"). Without it only "Saved NAME" is read out. */
    savedText?: (draft: D, mode: EditMode, item: T | null) => string | null;
    /** Restores a removed item. When given, delete happens at once and offers Undo. */
    undoRemove?: (item: T) => Promise<string | null>;
    /** Replaces the Add button (e.g. an import-from-file button). */
    addAction?: Snippet;
    row: Snippet<[T, RowActions]>;
    /** The row draws its own Edit and Remove (with the actions it is given); the list draws none. */
    rowActions?: boolean;
    /** The section an item is in; a heading is drawn where it changes, so `items` come sorted by it. */
    groupOf?: (item: T) => string;
    /** What a section's heading reads; its name without this. */
    groupTitle?: (group: string) => string;
    /** "Delete" (the default) destroys something; "Remove" takes it off a list. */
    removeWord?: 'Delete' | 'Remove';
    editor?: Snippet<[EditorContext<T, D>]>;
    loading?: boolean;
    /** A list-level problem (could not load). */
    error?: string | null;
    /** Moves the item at `from` to index `to` (both in `items`). Given: the list can be reordered. Resolve to
        an error message for the user, or null on success. */
    reorder?: (from: number, to: number) => Promise<string | null>;
  }

  let {
    items, getKey, noun, nounPlural = `${noun}s`, itemLabel, searchText, searchThreshold = 6, empty,
    createDraft, editDraft, validate, save, savedText, remove, removeWarning, undoRemove, addAction, row, editor,
    loading = false, error = null, reorder, rowActions = false, groupOf, groupTitle = (g) => g, removeWord = 'Delete',
  }: Props = $props();

  let editing = $state<{ mode: EditMode; key: string | null } | null>(null);
  let draft = $state<D | null>(null);
  let baseline = '';
  let submitted = $state(false);
  let saving = $state(false);
  let saveError = $state<string | null>(null);
  /** An action waiting on "Discard changes?" (open another editor, cancel, …). */
  let pendingDiscard = $state<null | (() => void)>(null);
  let confirmRemoveKey = $state<string | null>(null);
  let removing = $state(false);
  let removeError = $state<string | null>(null);
  let undoNotice = $state<{ item: T; label: string } | null>(null);
  let undoTimer: ReturnType<typeof setTimeout> | undefined;
  let status = $state('');
  /** The visible result of the last save, when the page gave one (savedText). */
  let savedNote = $state<string | null>(null);
  let query = $state('');
  let rootEl: HTMLDivElement | undefined = $state();
  let returnFocus: HTMLElement | null = null;

  const editingItem = $derived(
    editing?.mode === 'edit' ? (items.find((i) => getKey(i) === editing!.key) ?? null) : null
  );
  const errors = $derived(
    draft && editing && validate ? validate(draft, { mode: editing.mode, item: editingItem, submitted }) : {}
  );
  const errorCount = $derived(Object.keys(errors).length);
  const dirty = $derived(!!draft && JSON.stringify($state.snapshot(draft)) !== baseline);
  const editorTitle = $derived(
    editing?.mode === 'create' ? `New ${noun}` : editingItem ? `Edit ${itemLabel(editingItem)}` : ''
  );
  const showSearch = $derived(!!searchText && items.length >= searchThreshold);
  const filtered = $derived.by(() => {
    const q = query.trim().toLowerCase();
    if (!q || !searchText) return items;
    return items.filter((i) => searchText(i).toLowerCase().includes(q));
  });

  /** Reordering is offered on the whole, unfiltered list, with no editor open (indices then mean `items`). */
  const canReorder = $derived(!!reorder && !editing && !query.trim() && items.length > 1);
  let dragFrom = $state<number | null>(null);
  let dropAt = $state<number | null>(null);
  let reorderError = $state<string | null>(null);
  let moving = false;

  async function move(from: number, to: number, focusKey?: string) {
    if (!reorder || moving || from === to || to < 0 || to >= items.length) return;
    const label = itemLabel(items[from]);
    moving = true;
    reorderError = null;
    const failure = await reorder(from, to);
    moving = false;
    if (failure) {
      reorderError = failure;
      announce(failure);
      return;
    }
    announce(`Moved ${label} to position ${to + 1} of ${items.length}`);
    if (focusKey) {
      await tick();
      // Back to the moved item: its Move up, or Move down where up no longer applies.
      const row = rootEl?.querySelector<HTMLElement>(`[data-sk-key="${CSS.escape(focusKey)}"]`);
      const target = row?.querySelector<HTMLButtonElement>('[data-sk-move="up"]:not(:disabled)')
        ?? row?.querySelector<HTMLButtonElement>('[data-sk-move="down"]:not(:disabled)');
      target?.focus();
    }
  }

  function onRowKey(e: KeyboardEvent, index: number, key: string) {
    if (!canReorder || !e.altKey || (e.key !== 'ArrowUp' && e.key !== 'ArrowDown')) return;
    e.preventDefault();
    void move(index, e.key === 'ArrowUp' ? index - 1 : index + 1, key);
  }

  function onDragStart(e: DragEvent, index: number) {
    if (!canReorder) return;
    dragFrom = index;
    e.dataTransfer?.setData('text/plain', String(index));
    if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move';
  }

  function onDragOver(e: DragEvent, index: number) {
    if (dragFrom === null) return;
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
    dropAt = index;
  }

  function onDrop(e: DragEvent, index: number) {
    if (dragFrom === null) return;
    e.preventDefault();
    const from = dragFrom;
    dragFrom = dropAt = null;
    void move(from, index);
  }

  function onDragEnd() {
    dragFrom = dropAt = null;
  }

  const unregister = unsaved.register({
    label: () => (editing?.mode === 'create' ? `the new ${noun}` : editingItem ? itemLabel(editingItem) : noun),
    dirty: () => dirty,
    discard: () => close(false),
  });
  onDestroy(() => {
    unregister();
    clearTimeout(undoTimer);
  });

  /** Run `action` now, or after the user agrees to drop the open editor's changes. */
  function guarded(action: () => void) {
    if (dirty) pendingDiscard = action;
    else action();
  }

  function announce(text: string) {
    // Re-set even when equal, so a second identical message is still read out.
    status = '';
    void tick().then(() => (status = text));
  }

  /** Opens the new-item editor filled in with `draft` (after any unsaved changes are settled). */
  export function startCreate(draft: D, trigger: EventTarget | null = null) {
    guarded(() => void open('create', null, trigger, draft));
  }

  async function open(mode: EditMode, item: T | null, trigger: EventTarget | null, given?: D) {
    const start = given ?? (mode === 'create' ? createDraft?.() : item && editDraft?.(item));
    if (!start) return;
    returnFocus = trigger instanceof HTMLElement ? trigger : null;
    confirmRemoveKey = null;
    savedNote = null;
    editing = { mode, key: item ? getKey(item) : null };
    draft = start;
    baseline = JSON.stringify($state.snapshot(draft));
    submitted = false;
    saveError = null;
    pendingDiscard = null;
    await tick();
    rootEl
      ?.querySelector<HTMLElement>('[data-sk-editor] :is(input, select, textarea):not(:disabled):not([type="hidden"])')
      ?.focus();
  }

  function close(restoreFocus = true) {
    editing = null;
    draft = null;
    submitted = false;
    saveError = null;
    pendingDiscard = null;
    if (restoreFocus) {
      const target = returnFocus;
      void tick().then(() => {
        if (target?.isConnected) target.focus();
        else rootEl?.querySelector<HTMLElement>('.sk-add')?.focus();
      });
    }
    returnFocus = null;
  }

  function cancel() {
    guarded(() => close());
  }

  async function submit(event: SubmitEvent) {
    event.preventDefault();
    if (!draft || !editing || !save || saving) return;
    submitted = true;
    await tick();
    if (errorCount > 0) {
      rootEl?.querySelector<HTMLElement>('[data-sk-editor] [aria-invalid="true"]')?.focus();
      return;
    }
    const label = editing.mode === 'create' ? null : editingItem ? itemLabel(editingItem) : null;
    saving = true;
    saveError = null;
    const failure = await save(draft, editing.mode, editingItem);
    saving = false;
    if (failure) {
      saveError = failure;
      return;
    }
    const said = savedText?.(draft, editing.mode, editingItem) ?? null;
    savedNote = said;
    announce(said ?? (label ? `Saved ${label}` : `Added ${noun}`));
    close();
  }

  function onEditorKey(event: KeyboardEvent) {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    event.stopPropagation();
    if (pendingDiscard) pendingDiscard = null;
    else cancel();
  }

  async function askRemove(item: T, trigger: EventTarget | null) {
    if (undoRemove) return removeNow(item);
    returnFocus = trigger instanceof HTMLElement ? trigger : null;
    removeError = null;
    confirmRemoveKey = getKey(item);
    await tick();
    rootEl?.querySelector<HTMLElement>('[data-sk-confirm] .sk-keep')?.focus();
  }

  function keepItem() {
    confirmRemoveKey = null;
    removeError = null;
    const target = returnFocus;
    returnFocus = null;
    void tick().then(() => target?.focus());
  }

  async function removeNow(item: T) {
    if (!remove || removing) return;
    const label = itemLabel(item);
    const at = filtered.indexOf(item);
    removing = true;
    removeError = null;
    const failure = await remove(item);
    removing = false;
    if (failure) {
      removeError = failure;
      if (undoRemove) announce(failure);
      return;
    }
    confirmRemoveKey = null;
    returnFocus = null;
    announce(`${removeWord}d ${label}`);
    if (undoRemove) {
      clearTimeout(undoTimer);
      undoNotice = { item, label };
      undoTimer = setTimeout(() => (undoNotice = null), 10_000);
    }
    // Focus the neighbour that took the deleted row's place, else the Add button.
    await tick();
    const buttons = rootEl?.querySelectorAll<HTMLElement>('.sk-item .sk-item-first');
    (buttons?.[Math.min(at, (buttons?.length ?? 1) - 1)] ?? rootEl?.querySelector<HTMLElement>('.sk-add'))?.focus();
  }

  async function undo() {
    if (!undoNotice || !undoRemove) return;
    const { item, label } = undoNotice;
    undoNotice = null;
    clearTimeout(undoTimer);
    const failure = await undoRemove(item);
    announce(failure ?? `Restored ${label}`);
  }
</script>

{#snippet editorFrame()}
  {#if draft && editing}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <form class="editor" data-sk-editor aria-label={editorTitle} onsubmit={submit} onkeydown={onEditorKey} novalidate>
      <div class="editor-title">{editorTitle}</div>
      {@render editor?.({ draft, errors, mode: editing.mode, item: editingItem })}
      {#if saveError}<div class="sk-error save-error" role="alert">{saveError}</div>{/if}
      {#if pendingDiscard}
        <div class="discard" role="alertdialog" aria-label="Discard changes?">
          <span>Discard your changes to {editing.mode === 'create' ? `the new ${noun}` : editingItem ? itemLabel(editingItem) : noun}?</span>
          <!-- svelte-ignore a11y_autofocus -->
          <button type="button" class="sk-btn" autofocus onclick={() => (pendingDiscard = null)}>Keep editing</button>
          <button type="button" class="sk-btn sk-btn-danger" onclick={() => { const next = pendingDiscard; pendingDiscard = null; close(false); next?.(); }}>Discard</button>
        </div>
      {:else}
        <div class="editor-actions">
          <button type="submit" class="sk-btn sk-btn-primary" disabled={saving || (editing.mode === 'edit' && !dirty)}>
            {saving ? 'Saving…' : editing.mode === 'create' ? `Add ${noun}` : 'Save changes'}
          </button>
          <button type="button" class="sk-btn" onclick={cancel}>Cancel</button>
          {#if submitted && errorCount > 0}
            <span class="sk-error">{errorCount === 1 ? 'One field needs attention' : `${errorCount} fields need attention`}</span>
          {:else if editing.mode === 'edit' && !dirty}
            <span class="sk-hint">No changes yet</span>
          {/if}
        </div>
      {/if}
    </form>
  {/if}
{/snippet}

<div class="collection" bind:this={rootEl}>
  <div class="toolbar">
    <span class="count" aria-live="polite">
      {#if loading && items.length === 0}Loading…{:else}{items.length} {items.length === 1 ? noun : nounPlural}{/if}
    </span>
    {#if showSearch}
      <input type="search" class="sk-input search" bind:value={query} placeholder="Filter {nounPlural}"
        aria-label="Filter {nounPlural}" />
    {/if}
    <span class="spacer"></span>
    {#if addAction}
      {@render addAction()}
    {:else if createDraft && editor}
      <button type="button" class="sk-btn sk-btn-primary sk-add" disabled={editing?.mode === 'create'}
        onclick={(e) => { const t = e.currentTarget; guarded(() => void open('create', null, t)); }}>+ Add {noun}</button>
    {/if}
  </div>

  {#if error}<div class="sk-error list-error" role="alert">{error}</div>{/if}
  {#if reorderError}<div class="sk-error list-error" role="alert">{reorderError}</div>{/if}

  {#if undoNotice}
    <div class="undo" role="status">
      <span>Removed {undoNotice.label}.</span>
      <button type="button" class="sk-btn sk-btn-quiet" onclick={undo}>Undo</button>
    </div>
  {/if}

  {#if savedNote && !editing}
    <!-- Read out by the status region below; this is the copy that stays on screen. -->
    <div class="saved" data-testid="collection-saved">{savedNote}</div>
  {/if}

  {#if editing?.mode === 'create'}{@render editorFrame()}{/if}

  {#if items.length === 0 && !loading}
    {#if editing?.mode !== 'create'}
      <div class="empty">{#if typeof empty === 'string'}{empty}{:else}{@render empty()}{/if}</div>
    {/if}
  {:else if filtered.length === 0}
    <div class="empty">
      No {nounPlural} match “{query}”.
      <button type="button" class="sk-btn sk-btn-quiet" onclick={() => (query = '')}>Clear filter</button>
    </div>
  {:else}
    <ul class="items" aria-label={nounPlural}>
      {#each filtered as item, at (getKey(item))}
        {#if groupOf && (at === 0 || groupOf(filtered[at - 1]) !== groupOf(item))}
          <li class="sk-group" role="presentation"><h4>{groupTitle(groupOf(item))}</h4></li>
        {/if}
        {@const key = getKey(item)}
        {@const label = itemLabel(item)}
        {@const index = canReorder ? items.indexOf(item) : -1}
        <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
        <li class="sk-item" class:editing={editing?.mode === 'edit' && editing.key === key} data-sk-key={key}
          class:dragging={dragFrom !== null && dragFrom === index} class:drop-target={dropAt !== null && dropAt === index && dragFrom !== index}
          onkeydown={(e) => onRowKey(e, index, key)}
          ondragover={(e) => onDragOver(e, index)} ondrop={(e) => onDrop(e, index)}>
          {#if editing?.mode === 'edit' && editing.key === key}
            {@render editorFrame()}
          {:else}
            <div class="item-row" class:tight={rowActions}>
              {#if canReorder}
                <span class="drag-handle" draggable="true" role="img" aria-label="Drag to reorder {label}" title="Drag to reorder"
                  data-testid="collection-drag-handle"
                  ondragstart={(e) => onDragStart(e, index)} ondragend={onDragEnd}>⠿</span>
              {/if}
              <div class="item-main">{@render row(item, {
                edit: (e) => { const t = e.currentTarget; guarded(() => void open('edit', item, t)); },
                remove: (e) => void askRemove(item, e.currentTarget)
              })}</div>
              {#if confirmRemoveKey !== key && !rowActions}
                <div class="item-actions">
                  {#if canReorder}
                    <button type="button" class="sk-btn sk-btn-quiet sk-move" data-sk-move="up" aria-label="Move {label} up"
                      title="Move up (Alt+↑)" disabled={index === 0} onclick={() => void move(index, index - 1, key)}>↑</button>
                    <button type="button" class="sk-btn sk-btn-quiet sk-move" data-sk-move="down" aria-label="Move {label} down"
                      title="Move down (Alt+↓)" disabled={index === items.length - 1} onclick={() => void move(index, index + 1, key)}>↓</button>
                  {/if}
                  {#if editDraft && editor}
                    <button type="button" class="sk-btn sk-btn-quiet sk-item-first" aria-label="Edit {label}"
                      onclick={(e) => { const t = e.currentTarget; guarded(() => void open('edit', item, t)); }}>Edit</button>
                  {/if}
                  {#if remove}
                    <button type="button" class="sk-btn sk-btn-quiet" class:sk-item-first={!(editDraft && editor)}
                      aria-label="Delete {label}" onclick={(e) => askRemove(item, e.currentTarget)}>Delete</button>
                  {/if}
                </div>
              {/if}
            </div>
            {#if confirmRemoveKey === key}
              <div class="confirm" data-sk-confirm role="alertdialog" tabindex="-1" aria-label="{removeWord} {label}?"
                onkeydown={(e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); keepItem(); } }}>
                <div class="confirm-text">
                  <strong>{removeWord} {label}?</strong>
                  {#if removeWarning}<span class="sk-hint">{removeWarning(item)}</span>{/if}
                  {#if removeError}<span class="sk-error" role="alert">{removeError}</span>{/if}
                </div>
                <div class="confirm-actions">
                  <button type="button" class="sk-btn sk-keep" onclick={keepItem}>Keep</button>
                  <button type="button" class="sk-btn sk-btn-danger" disabled={removing} onclick={() => removeNow(item)}>
                    {removing ? (removeWord === 'Remove' ? 'Removing…' : 'Deleting…') : removeWord}
                  </button>
                </div>
              </div>
            {/if}
          {/if}
        </li>
      {/each}
    </ul>
  {/if}

  <div class="sk-visually-hidden" role="status" aria-live="polite">{status}</div>
</div>

<style>
  .collection { display: flex; flex-direction: column; gap: 8px; margin-top: 8px; }
  .saved { padding: 6px 10px; border: 1px solid var(--border); border-radius: 5px; background-color: var(--surface-base); font-size: 0.88em; }
  .toolbar { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
  .count { font-size: 0.82em; color: var(--text-subtle); }
  .search { max-width: 16rem; }
  .spacer { flex: 1; }
  .items { list-style: none; margin: 0; padding: 0; border: 1px solid var(--border); border-radius: 6px; }
  .sk-item { border-bottom: 1px solid var(--border); }
  .sk-item:last-child { border-bottom: none; }
  .sk-group { padding: 12px 12px 4px; }
  .sk-group { background-color: color-mix(in srgb, var(--text-primary) 6%, transparent); border-bottom: 1px solid var(--border); padding: 8px 12px; }
  .sk-group:first-child { border-radius: 6px 6px 0 0; }
  .sk-group h4 { margin: 0; font-size: 0.86em; font-weight: 600; color: var(--text-muted); }
  .sk-item.editing { background-color: var(--surface-base); }
  .item-row { display: flex; align-items: flex-start; gap: 12px; padding: 10px 12px; }
  .item-row.tight { padding: 6px 12px 8px; }
  .item-row:hover { background-color: color-mix(in srgb, var(--bg-hover) 50%, transparent); }
  .item-main { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 4px; }
  .item-actions { display: flex; gap: 2px; flex-shrink: 0; }
  .drag-handle { cursor: grab; color: var(--text-subtle); user-select: none; padding: 2px 0; line-height: 1.4; }
  .sk-item.dragging { opacity: 0.5; }
  .sk-item.drop-target { box-shadow: inset 0 2px 0 var(--accent); }
  .sk-move { min-width: 2em; }
  .confirm {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding: 10px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 8%, transparent);
    border-top: 1px solid color-mix(in srgb, var(--intent-error) 40%, transparent);
  }
  .confirm-text { display: flex; flex-direction: column; gap: 2px; font-size: 0.9em; }
  .confirm-actions { display: flex; gap: 6px; flex-shrink: 0; }
  .editor {
    padding: 14px;
    border: 1px solid var(--accent);
    border-radius: 6px;
    background-color: var(--surface-base);
  }
  .sk-item .editor { border: none; border-left: 3px solid var(--accent); border-radius: 0; }
  .editor-title { font-weight: 600; font-size: 0.95em; margin-bottom: 12px; color: var(--text-primary); }
  .editor-actions, .discard { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-top: 4px; }
  .discard { font-size: 0.9em; }
  .save-error { margin-bottom: 8px; }
  .empty {
    padding: 18px;
    text-align: center;
    font-size: 0.9em;
    color: var(--text-muted);
    border: 1px dashed var(--border);
    border-radius: 6px;
  }
  .undo {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 0.88em;
    padding: 6px 10px;
    border-radius: 5px;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
  }
  .list-error { padding: 4px 0; }
</style>
