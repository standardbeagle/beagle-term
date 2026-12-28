<script lang="ts">
  /**
   * A link on a terminal's screen (`WatchScreen.svelte`) — a file path tapped, an address pressed and held, or one
   * chosen from the screen's Links list — and what the phone can do with it. What is offered comes from the model the
   * desktop's link menu shares (`link-actions.ts`), so the two never disagree on what a link offers; this sheet only
   * performs it. A path opens in the phone's file viewer (`FileBrowser.svelte`), offers itself — copied, put into the compose
   * box for the agent — and Download, which hands it to the Files sheet (`FilesSheet.svelte`): the host resolves the
   * path as the terminal printed it, the same rule as a desktop click, and the Files sheet says what the `files`
   * scope allows. An address opens in the phone's browser, or is copied; one on the computer itself (`localhost`) opens here
   * through the web host where it does that (`phone-page.svelte.ts`); the sheet says where the page is and offers to open it there.
   *
   * With `links` (the Links button), the sheet first lists the screen's links; choosing one shows its actions.
   */
  import BottomSheet from './BottomSheet.svelte';
  import type { PageInTheWay } from '../phone-page.svelte';
  import { canOpenOnPhone, linkActions, linkText, onComputerOnly, type LinkActionId, type MenuLink } from '$lib/utils/link-actions';

  interface Props {
    /** The link to act on; absent while choosing from `links`. */
    link?: MenuLink | null;
    /** The screen's links, to choose one from first. */
    links?: MenuLink[];
    /** Put the path into the compose box; absent when this phone cannot type into the terminal. */
    oninsert?: (text: string) => void;
    /** Save the file to this phone (the path without its line); absent where the view offers no Files sheet. */
    ondownload?: (path: string) => void;
    /** Open the file in the phone's viewer (the path without its line); absent where there is none. */
    onview?: (path: string) => void;
    /** Open one of the computer's own pages on this phone (`phone-page.svelte.ts`): null when the browser has it, else the page whose address it would take, or why not. */
    onphone?: (url: string, over?: string) => Promise<string | PageInTheWay | null>;
    /** Have the computer open one of its own pages (`computer-link.ts`): null when it was handed over, else why not. */
    oncomputer?: (url: string) => Promise<string | null>;
    /** Why this phone may not have it do that. */
    computerWhy?: string;
    onclose: () => void;
  }

  let { link = null, links = [], oninsert, ondownload, onview, onphone, oncomputer, computerWhy, onclose }: Props = $props();

  let picked = $state<MenuLink | null>(null);
  const shown = $derived(picked ?? link);
  const label = $derived(shown ? linkText(shown) : '');
  const actions = $derived(shown
    ? linkActions(shown, { surface: 'phone', canType: !!oninsert, canSave: !!ondownload, hasOverlays: !!onview, hasComputer: !!oncomputer, hasPages: !!onphone })
        .filter((a) => a.id !== 'save-local' || !!ondownload)
    : []);
  let copied = $state<'yes' | 'no' | null>(null);
  let computer = $state<{ busy: boolean; text: string } | null>(null);

  async function openOnComputer(url: string) {
    if (computer?.busy) return;
    computer = { busy: true, text: 'Asking the computer…' };
    const why = await oncomputer!(url);
    computer = { busy: false, text: why ?? 'Handed to BeagleTerm on the computer.' };
  }

  /** Asked for, and another server's page has the address it would get. */
  let inTheWay = $state<{ page: PageInTheWay; url: string } | null>(null);

  async function openOnPhone(url: string, over?: string) {
    if (computer?.busy) return;
    computer = { busy: true, text: 'Opening…' };
    const why = await onphone!(url, over);
    inTheWay = why && typeof why === 'object' ? { page: why, url } : null;
    if (typeof why === 'string') computer = { busy: false, text: why };
    else if (inTheWay) computer = null;
    else onclose();
  }

  /** The test ids the path sheet always had, so a path's buttons keep their names. */
  const TEST_IDS: Partial<Record<LinkActionId, string>> = {
    'copy-path': 'path-sheet-copy',
    'save-local': 'path-sheet-download',
    'open-viewer': 'path-sheet-open',
    'insert-path': 'path-sheet-insert',
    open: 'link-sheet-open',
    'open-on-phone': 'link-sheet-phone',
    'open-on-computer': 'link-sheet-computer',
    'copy-link': 'link-sheet-copy'
  };

  async function copy(text: string) {
    try {
      await navigator.clipboard.writeText(text);
      copied = 'yes';
    } catch {
      copied = 'no';
    }
  }

  function perform(id: LinkActionId) {
    const l = shown;
    if (!l) return;
    if (l.kind === 'url') {
      if (id === 'open') { window.open(l.url, '_blank', 'noopener,noreferrer'); onclose(); }
      else if (id === 'open-on-phone') void openOnPhone(l.url);
      else if (id === 'open-on-computer') void openOnComputer(l.url);
      else if (id === 'copy-link') void copy(l.url);
      return;
    }
    if (id === 'copy-path') void copy(label);
    else if (id === 'save-local') ondownload?.(l.path);
    else if (id === 'open-viewer') onview?.(l.path);
    else if (id === 'insert-path') { oninsert?.(label); onclose(); }
  }
</script>

<BottomSheet title={shown ? (shown.kind === 'url' ? 'Link' : 'File path') : 'Links on this screen'} {onclose}
  testid={shown?.kind === 'url' ? 'link-sheet' : shown ? 'path-sheet' : 'links-sheet'} compact padded>
  {#if shown}
    <p class="path" data-testid="path-sheet-path">{label}</p>
    {#if onComputerOnly(shown)}
      <p class="note" data-testid="link-sheet-on-computer">
        {#if onphone && canOpenOnPhone(shown)}
          This page is on the computer itself. On this phone, a sign-in that returns to localhost and calls to other localhost ports do not work.
        {:else}
          This page is on the computer itself, so this phone cannot open it.
        {/if}
        {computerWhy ?? ''}
      </p>
    {/if}
    <div class="actions">
      {#each actions as a (a.id)}
        <button type="button" class="action" onclick={() => perform(a.id)} data-testid={TEST_IDS[a.id] ?? `link-sheet-${a.id}`}>
          {a.label}
        </button>
      {/each}
    </div>
    {#if inTheWay}
      {@const { page, url } = inTheWay}
      <p class="note" role="status" data-testid="link-sheet-in-the-way">
        This closes localhost:{page.port} on {page.computer}, whose address this page gets. Close its browser tab first: it could read the new page.
      </p>
      <div class="actions">
        <button type="button" class="action" onclick={() => void openOnPhone(url, page.id)} data-testid="link-sheet-phone-over">Its tab is closed, open this page</button>
      </div>
    {/if}
    {#if computer}<p class="note" role="status" data-testid="link-sheet-computer-status">{computer.text}</p>{/if}
    {#if copied}
      <p class="note" role="status" data-testid="path-sheet-status">
        {copied === 'yes' ? 'Copied.' : `This browser would not copy it. Press and hold the ${shown.kind === 'url' ? 'address' : 'path'} to select it.`}
      </p>
    {/if}
  {:else if links.length === 0}
    <p class="note" data-testid="links-sheet-empty">This screen shows no web addresses or file paths right now.</p>
  {:else}
    <ul class="pick">
      {#each links as l (l.kind + linkText(l))}
        <li>
          <button type="button" class="pick-item" data-testid="links-sheet-item" onclick={() => (picked = l)}>
            <span class="kind">{l.kind === 'url' ? 'Link' : 'File'}</span><span class="text">{linkText(l)}</span>
          </button>
        </li>
      {/each}
    </ul>
  {/if}
</BottomSheet>

<style>
  .path {
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    font-size: 14px;
    overflow-wrap: anywhere;
    user-select: text;
    margin: 0 0 12px;
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .action {
    min-height: 44px;
    padding: 0 16px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }

  .pick {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .pick-item {
    width: 100%;
    min-height: 44px;
    display: flex;
    gap: 10px;
    align-items: center;
    padding: 10px 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    text-align: left;
  }

  .pick-item .kind {
    font-size: 12px;
    color: var(--text-muted);
    flex: none;
    min-width: 2.5em;
  }

  .pick-item .text {
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    overflow-wrap: anywhere;
  }

  .note {
    margin: 10px 0 0;
    font-size: 13px;
    color: var(--text-muted);
  }

  .note + .actions {
    margin-top: 12px;
  }
</style>
