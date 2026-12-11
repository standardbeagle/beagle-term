<script lang="ts">
  /**
   * One terminal, opened from the inbox (DESIGN.md "Mobile UI › Terminal view", W5): its live screen, and — where
   * the phone may type — quick answers read from the screen, a key bar, and a compose box.
   *
   * Typing is offered for an agent's terminal, and for a plain shell only when this phone has the Full terminal
   * scope. Whatever is offered, the session server decides: it refuses a secret prompt, an unsent line at the
   * computer, or a terminal another window holds (then "Type anyway" resends naming that window, which keeps the
   * terminal and shows every key). The screen itself is read-only: the phone never attaches or resizes it.
   */
  import { onMount } from 'svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import type { ActivityState } from '$lib/utils/activity-state';
  import type { MobileTransport } from '../transport';
  import { createTerminalView, type TerminalTarget } from '../terminal-view.svelte';
  import { KEYS, type KeyName } from '../screen-model';
  import WatchScreen from './WatchScreen.svelte';
  import PathSheet from './PathSheet.svelte';
  import type { ScreenLink } from '../screen-layout';
  import { fitVisualViewport } from '../visual-viewport';
  import { quickReplies } from '../quick-replies.svelte';
  import QuickReplies from './QuickReplies.svelte';
  import MicButton from './MicButton.svelte';
  import FilesSheet from './FilesSheet.svelte';
  import { createFileTransfer } from '../file-transfer.svelte';
  import { pastedFiles } from '$lib/utils/terminal-image-paste';
  import { droppedFiles } from '$lib/utils/host-file-transfer';

  interface Props {
    transport: MobileTransport;
    target: TerminalTarget;
    name: string;
    /** The device's scopes (`terminal` = Full terminal). */
    scopes: readonly string[];
    onclose: () => void;
  }

  let { transport, target, name, scopes, onclose }: Props = $props();

  // One view per opened terminal: the parent keys this component on the process id.
  // svelte-ignore state_referenced_locally
  const view = createTerminalView(transport, target, { scopes });

  onMount(() => {
    view.start();
    return () => view.stop();
  });

  $effect(() => view.setScopes(scopes));

  // Files: attach (to the terminal's computer, its path typed at the prompt as any key the phone sends), send, save.
  const files = createFileTransfer(transport, () => view.target, () => scopes, {
    type: (text) => view.keys(text)
  });
  let filesOpen = $state(false);
  /** Opens the Files sheet, optionally offering `path` to save — the hook a tapped path in the terminal uses. */
  export function openFiles(path = ''): void {
    filesPath = path;
    filesOpen = true;
  }
  let filesPath = $state('');

  /** A file pasted into the compose box, or dropped on the view, is attached like one chosen in the sheet. */
  function attachFrom(list: File[], e: Event): void {
    if (!list.length) return;
    e.preventDefault();
    if (!view.canType) {
      openFiles();
      void files.upload(list);
      return;
    }
    void files.attach(list);
  }
  $effect(() => view.setAgent(target.agent));

  const ring = $derived.by((): ActivityState | null => {
    const s = view.screen?.state;
    if (view.screen?.exited) return 'disconnected';
    if (s === 'needs-input') return 'needs-input';
    if (s === 'working') return 'working';
    if (s === 'idle') return 'ready';
    return null;
  });

  const BAR: KeyName[] = ['esc', 'tab', 'up', 'down', 'left', 'right', 'ctrlC', 'pageUp', 'pageDown', 'enter'];

  let text = $state('');
  async function send() {
    if (await view.compose(text)) text = '';
  }
  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      void send();
    }
  }

  const sending = $derived(view.status?.kind === 'sending');

  /** The link whose sheet is open: a path tapped, a link held, or (with `links`) the screen's list to choose from. */
  let path = $state<ScreenLink | null>(null);
  let links = $state<ScreenLink[] | null>(null);
  function closeLinks() {
    path = null;
    links = null;
  }
  function insert(label: string) {
    text = text && !/\s$/.test(text) ? `${text} ${label}` : `${text}${label}`;
  }
</script>

<section class="term" use:fitVisualViewport data-testid="terminal-view" data-process-id={target.processId} aria-label="Terminal {name}"
  ondragover={(e) => { if (e.dataTransfer?.types.includes('Files')) e.preventDefault(); }}
  ondrop={(e) => attachFrom(droppedFiles(e.dataTransfer).files, e)}>
  <header class="head">
    <button type="button" class="back" onclick={onclose} data-testid="terminal-back" aria-label="Back to the inbox">‹</button>
    {#if ring}<StateRing state={ring} announce={false} />{/if}
    <h2 class="name">{name}</h2>
    {#if !view.screen?.exited}
      <button type="button" class="files" onclick={() => openFiles()} data-testid="terminal-files" aria-label="Files">Files</button>
    {/if}
  </header>

  {#if view.watchError}
    <p class="banner" role="alert" data-testid="terminal-watch-error">{view.watchError}</p>
  {/if}

  {#if view.screen}
    <WatchScreen screen={view.screen} onpath={(link) => { links = null; path = link; }}
      onlinks={(all, link) => { links = link ? null : all; path = link ?? null; }} />
  {:else if !view.watchError}
    <p class="muted center">Loading the screen…</p>
  {/if}

  {#if view.screen?.exited}
    <p class="muted" data-testid="terminal-ended">This terminal has ended.</p>
  {:else if view.canType}
    {#if view.answers.length}
      <div class="answers" role="group" aria-label="Quick answers" data-testid="terminal-answers">
        {#each view.answers as a (a.keys)}
          <button type="button" class="answer" disabled={sending} onclick={() => void view.answer(a)}
            data-testid="terminal-answer" data-keys={a.keys}>{a.label}</button>
        {/each}
      </div>
    {/if}

    {#if view.status && view.status.kind !== 'sending'}
      <div class="status" data-kind={view.status.kind} role="status" data-testid="terminal-status">
        <span>{view.status.text}</span>
        {#if view.status.holderClientId}
          <button type="button" class="link" onclick={() => void view.typeAnyway()} data-testid="terminal-type-anyway">Type anyway</button>
        {/if}
        <button type="button" class="link" onclick={() => view.dismissStatus()} aria-label="Dismiss">✕</button>
      </div>
    {/if}

    <div class="keys" role="toolbar" aria-label="Keys" data-testid="terminal-keys">
      {#each BAR as k (k)}
        <button type="button" class="key" disabled={sending} onclick={() => void view.keys(KEYS[k].keys)}
          data-testid="terminal-key" data-key={k} aria-label={k}>{KEYS[k].label}</button>
      {/each}
    </div>

    {#if target.agent && !view.answers.length}
      <QuickReplies replies={quickReplies.list} disabled={sending} onreply={(t) => void view.compose(t)} />
    {/if}

    <form class="compose" onsubmit={(e) => { e.preventDefault(); void send(); }}>
      <textarea bind:value={text} rows="1" maxlength="4096" placeholder={target.agent ? 'Message the agent' : 'Type a command'}
        enterkeyhint="send" onkeydown={onKeydown} onpaste={(e) => attachFrom(pastedFiles(e.clipboardData), e)}
        data-testid="terminal-compose" aria-label="Compose"></textarea>
      <MicButton value={text} onvalue={(v) => (text = v)} disabled={sending} />
      <button type="submit" class="send" disabled={sending || !text.trim()} data-testid="terminal-send">Send</button>
    </form>
  {:else}
    <p class="muted readonly" data-testid="terminal-readonly">
      Read-only. This is a plain shell; to type into shells from this phone, turn on “Full terminal” for it in
      BeagleTerm › Settings › Remote access on your computer.
    </p>
  {/if}
  {#if path || links}
    <PathSheet link={path} links={links ?? []} oninsert={view.canType && !view.screen?.exited ? insert : undefined}
      ondownload={(p) => { closeLinks(); openFiles(p); }} onclose={closeLinks} />
  {/if}

  {#if files.status && !filesOpen}
    <div class="status" data-kind={files.status.kind === 'error' ? 'refused' : 'sent'} role="status" data-testid="terminal-files-status">
      <span>{files.status.text}</span>
      <button type="button" class="link" onclick={() => files.dismiss()} aria-label="Dismiss">✕</button>
    </div>
  {/if}
</section>

{#if filesOpen}
  <FilesSheet {files} canType={view.canType} initialPath={filesPath} onclose={() => (filesOpen = false)} />
{/if}

<style>
  .term {
    position: fixed;
    inset: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: calc(8px + env(safe-area-inset-top)) calc(8px + env(safe-area-inset-right))
      calc(8px + env(safe-area-inset-bottom)) calc(8px + env(safe-area-inset-left));
    background: var(--surface-base);
    color: var(--text-primary);
  }

  .head {
    display: flex;
    align-items: center;
    gap: 8px;
    flex: none;
  }

  .back {
    min-width: 44px;
    min-height: 44px;
    border: none;
    background: transparent;
    color: var(--accent);
    font-size: 28px;
    line-height: 1;
  }

  .files {
    margin-left: auto;
    min-height: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }

  .name {
    font-size: 17px;
    font-weight: 650;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .term > :global(.watch) {
    flex: 1;
  }

  .answers,
  .keys {
    display: flex;
    gap: 6px;
    overflow-x: auto;
    flex: none;
    -webkit-overflow-scrolling: touch;
  }

  .answers {
    flex-wrap: wrap;
  }

  .answer,
  .key,
  .send {
    min-height: 44px;
    min-width: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 15px;
    flex: none;
  }

  .answer {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .compose {
    display: flex;
    gap: 6px;
    flex: none;
  }

  .compose textarea {
    flex: 1;
    min-height: 44px;
    max-height: 120px;
    padding: 10px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 16px;
    resize: none;
  }

  .send {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
  }

  button:disabled {
    opacity: 0.5;
  }

  .status {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    border-radius: 10px;
    font-size: 14px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
  }

  .status span {
    flex: 1;
  }

  .status[data-kind='refused'],
  .status[data-kind='not-submitted'] {
    background: var(--intent-warning-bg);
    border-color: color-mix(in srgb, var(--intent-warning) 40%, transparent);
  }

  .link {
    min-height: 32px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
  }

  .banner {
    padding: 10px 12px;
    border-radius: 10px;
    background: var(--intent-warning-bg);
    font-size: 14px;
  }

  .muted {
    color: var(--text-muted);
    font-size: 14px;
  }

  .center {
    text-align: center;
    margin-top: 20vh;
  }

  .readonly {
    padding: 10px 4px;
  }
</style>
