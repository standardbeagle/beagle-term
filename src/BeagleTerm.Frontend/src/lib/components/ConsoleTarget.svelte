<script lang="ts">
  /**
   * The entry's one target button, `{machine} · {shell} ▾`, and the target dialog it opens (docs/features/cli.md,
   * Decision 1). The machine and the shell are chosen independently; the Shell column comes FIRST, so a tap on a
   * machine — which applies at once — never loses a shell choice made before it. Nothing changes until applied.
   *
   * It replaces the old PS / bash toggle and takes no more width than it did.
   */
  import { onDestroy, tick } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { consoleStore, type OtherMachine } from '$lib/stores/console.svelte';
  import { addMachineTo } from '$lib/stores/console-add';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { connectionKindFromString } from '$lib/utils/connection';
  import {
    SHELL_NAMES,
    digitJumps,
    displayLabels,
    filterMachines,
    type ConsoleMachine,
    type ConsoleShell
  } from '$lib/utils/console-target';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import type { DesktopProcess } from '$lib/types/desktop';

  interface Props {
    cli: DesktopProcess | undefined;
    /** The machine the line's `@token` names for one command, if any; the button shows it dashed. */
    oneShot?: ConsoleMachine | null;
    /** An `@word` that names no machine: the button reads `@word ?`. */
    unknownOneShot?: string | null;
    /** The old per-desktop toggle, for a daemon that has no console ops. */
    fallbackBash: boolean;
    psBashLoaded: boolean;
    psBashError?: string | null;
    /** The entry is at the top: the dialog opens downward, toward the list. */
    entryAtTop?: boolean;
    /** Finger-sized rows and button; by default while the last input was a touch (input-mode). */
    touch?: boolean;
    /** In a narrow bar: what gives its room to the machine's name (`shell`: `once` too). The tooltip and the dialog
        have the shell, and the dashed border says "once". */
    leaveOut?: 'nothing' | 'once' | 'shell';
    /** Applied: the one-shot token (if any) is removed from the line, and the live region says what changed. */
    onApplied?: (announcement: string) => void;
    /** The old toggle, for an older daemon. */
    onToggleBash?: () => void;
    /** Connect to another machine…: the Connection picker's Host box. */
    onConnectOther?: () => void;
    onClosed?: () => void;
  }

  let {
    cli, oneShot = null, unknownOneShot = null, fallbackBash, psBashLoaded, psBashError = null,
    entryAtTop = false, leaveOut = 'nothing', touch: touchAsked, onApplied, onToggleBash, onConnectOther, onClosed
  }: Props = $props();

  // Derived, not a prop's default: a default is read once, and the user changes between mouse and finger.
  const touch = $derived(touchAsked ?? inputMode.touch);
  const machines = $derived(consoleStore.machinesOf(cli));
  const labels = $derived(displayLabels(machines));
  const sticky = $derived(consoleStore.targetOf(cli));
  const effective = $derived(oneShot ?? sticky);
  const shell = $derived(consoleStore.shellOf(cli, fallbackBash));
  const status = $derived(consoleStore.statusOf(effective, cli));
  const unsupported = $derived(consoleStore.isUnsupported(cli?.id));
  const bashWarning = $derived(shell === 'ps-bash' && !psBashLoaded);
  const machineText = $derived(effective ? labels.get(effective.hostKey) ?? effective.label : '');
  const numberHint = $derived(machines.length > 1
    ? ' · ' + machines.filter((m) => m.number <= 9).map((m) => `Ctrl+Alt+${m.number} ${m.label}`).join(', ')
    : '');

  let open = $state(false);
  let pendingHost = $state<string | null>(null);
  let pendingShell = $state<ConsoleShell>('pwsh');
  let filter = $state('');
  let others = $state<OtherMachine[]>([]);
  let pendingOther = $state<OtherMachine | null>(null);
  let error = $state<string | null>(null);
  let confirmClose = $state<ConsoleMachine | null>(null);
  let busy = $state(false);
  let dialogEl = $state<HTMLDivElement | undefined>(undefined);
  let buttonEl = $state<HTMLButtonElement | undefined>(undefined);
  let listAbort: AbortController | null = null;
  let flash = $state(false);

  const shownMine = $derived(filterMachines(machines, filter));
  const shownOthers = $derived(filterMachines(
    others.filter((o) => !machines.some((m) => m.label.toLowerCase() === o.label.toLowerCase())), filter));
  const pendingLabel = $derived(pendingOther?.label
    ?? (pendingHost ? labels.get(pendingHost) ?? pendingHost : machineText));

  export function openDialog(): void {
    if (!cli) return;
    if (unsupported) { onToggleBash?.(); return; }
    pendingHost = sticky?.hostKey ?? null;
    pendingShell = shell;
    pendingOther = null;
    filter = '';
    error = null;
    confirmClose = null;
    open = true;
    void loadOthers();
    void tick().then(() => dialogEl?.querySelector<HTMLElement>('[data-autofocus]')?.focus());
  }

  /** `Ctrl+Alt+N`: retarget to machine N, keeping the shell. Answers whether a machine has that number. */
  export async function retargetNumber(n: number): Promise<boolean> {
    const m = machines.find((x) => x.number === n);
    if (!m || !cli) return false;
    await apply(m.hostKey, shell, null);
    return true;
  }

  function close(): void {
    open = false;
    listAbort?.abort();
    onClosed?.();
  }

  async function loadOthers(): Promise<void> {
    listAbort?.abort();
    const abort = (listAbort = new AbortController());
    const outcome = await tryRequest<{ connections: { kind: string; name: string; uri?: string; detail?: string; disabled?: boolean }[] }>(
      'connections:list', {}, { signal: abort.signal });
    if (abort.signal.aborted) return;
    const list: OtherMachine[] = [];
    if (!machines.some((m) => m.hostKey === 'local')) list.push({ kind: 'local', uri: '', label: 'This computer', detail: 'this computer' });
    if (outcome.ok) {
      for (const c of outcome.value.connections ?? []) {
        if (c.disabled || !c.uri || (c.kind !== 'wsl' && c.kind !== 'workspace')) continue;
        list.push({ kind: connectionKindFromString(c.kind), uri: c.uri, label: c.name, detail: c.kind === 'wsl' ? 'WSL' : 'SSH · ~/.ssh/config' });
      }
    }
    others = list;
  }

  async function apply(hostKey: string | null, nextShell: ConsoleShell, other: OtherMachine | null): Promise<void> {
    if (!cli || busy) return;
    busy = true;
    error = null;
    try {
      let target = hostKey;
      if (other) {
        const added = await addMachineTo(cli, other);
        if ('message' in added) { error = added.message; return; }
        target = added.hostKey;
      }
      const refused = await consoleStore.setTarget(cli, target, nextShell);
      if (refused) { error = refused.message; return; }
      const label = other?.label ?? (target ? labels.get(target) ?? target : machineText);
      onApplied?.(`Next command runs on ${label}, ${nextShell}`);
      flash = true;
      setTimeout(() => (flash = false), 150);
      if (open) close();
      buttonEl?.blur();
    } finally {
      busy = false;
    }
  }

  function chooseMachine(m: ConsoleMachine): void {
    // A tap on a machine applies at once, with whatever shell is selected (the Shell column is first).
    pendingHost = m.hostKey;
    pendingOther = null;
    void apply(m.hostKey, pendingShell, null);
  }

  function chooseOther(o: OtherMachine): void {
    pendingOther = o;
    pendingHost = null;
    void apply(null, pendingShell, o);
  }

  async function closeMachine(m: ConsoleMachine): Promise<void> {
    if (!cli) return;
    const refused = await consoleStore.closeMachine(cli, m.hostKey);
    confirmClose = null;
    if (refused) error = refused.message;
  }

  function onDialogKey(e: KeyboardEvent): void {
    if (e.key === 'Escape') {
      e.preventDefault();
      close();
      return;
    }
    const inFilter = (e.target as HTMLElement | null)?.dataset?.role === 'filter';
    if (e.key === 'Enter' && !(e.target as HTMLElement | null)?.closest('[data-action]')) {
      e.preventDefault();
      void apply(pendingOther ? null : pendingHost, pendingShell, pendingOther);
      return;
    }
    if (inFilter && digitJumps(filter, e.key)) {
      const m = machines.find((x) => x.number === Number(e.key));
      if (m) { e.preventDefault(); pendingHost = m.hostKey; pendingOther = null; }
      return;
    }
    if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && (inFilter || (e.target as HTMLElement | null)?.closest('[role="grid"]'))) {
      e.preventDefault();
      const rows = [...shownMine.map((m) => ({ host: m.hostKey, other: null as OtherMachine | null })),
        ...shownOthers.map((o) => ({ host: null as string | null, other: o }))];
      if (rows.length === 0) return;
      const at = rows.findIndex((r) => (r.other ? r.other === pendingOther : r.host === pendingHost && !pendingOther));
      const next = rows[(at + (e.key === 'ArrowDown' ? 1 : -1) + rows.length) % rows.length];
      pendingHost = next.host;
      pendingOther = next.other;
    }
  }

  function onShellKey(e: KeyboardEvent): void {
    if (['ArrowDown', 'ArrowUp', 'ArrowLeft', 'ArrowRight'].includes(e.key)) {
      e.preventDefault();
      pendingShell = pendingShell === 'pwsh' ? 'ps-bash' : 'pwsh';
    }
  }

  function onWindowPointer(e: PointerEvent): void {
    if (!open) return;
    const t = e.target as Node | null;
    if (t && (dialogEl?.contains(t) || buttonEl?.contains(t))) return;
    close();
  }

  $effect(() => {
    if (!open) return;
    window.addEventListener('pointerdown', onWindowPointer, true);
    return () => window.removeEventListener('pointerdown', onWindowPointer, true);
  });

  onDestroy(() => listAbort?.abort());

  const buttonTitle = $derived(
    (bashWarning ? `PsBash module failed to load: ${psBashError ?? 'unknown error'}. ` : '')
    + (unknownOneShot ? `@${unknownOneShot} is not the name of a machine here. ` : '')
    + (effective ? `Runs on ${effective.label}, ${shell}${cli?.console || machines.length > 1 ? '' : ''}. Change machine or shell (Ctrl+Alt+H)${numberHint}` : 'Change machine or shell')
  );
</script>

<button
  bind:this={buttonEl}
  type="button"
  class="target-button"
  class:other={effective && !effective.home}
  class:once={!!oneShot}
  class:unknown={!!unknownOneShot}
  class:touch
  class:flash
  class:no-once={leaveOut !== 'nothing'}
  class:no-shell={leaveOut === 'shell'}
  data-testid="console-target"
  data-status={unknownOneShot ? 'unknown' : status}
  aria-haspopup="dialog"
  aria-expanded={open}
  aria-label={effective ? `Runs on ${effective.label}, ${shell}. Change machine or shell` : 'Change machine or shell'}
  title={buttonTitle}
  onclick={() => (open ? close() : openDialog())}
>
  {#if unknownOneShot}
    <span class="machine">@{unknownOneShot} ?</span>
  {:else}
    {#if status === 'connecting'}<span class="arc" aria-hidden="true"></span>{/if}
    {#if status === 'failed'}<span class="off" aria-hidden="true">⊘</span>{/if}
    <span class="machine">{machineText}</span>
    <span class="sep of-shell">·</span>
    <span class="shell of-shell">{shell}</span>
    {#if bashWarning}<span class="warn" aria-hidden="true">⚠</span>{/if}
    {#if oneShot}<span class="sep of-once">·</span><span class="shell of-once">once</span>{/if}
  {/if}
  <span class="caret" aria-hidden="true">▾</span>
</button>

{#if open}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <div
    bind:this={dialogEl}
    class="target-dialog"
    class:down={entryAtTop}
    class:touch
    role="dialog"
    aria-label="Run the next command"
    tabindex="-1"
    data-testid="console-target-dialog"
    onkeydown={onDialogKey}
  >
    <div class="columns">
      <div class="shell-col">
        <div class="col-title" id="console-shell-title">Shell</div>
        <div role="radiogroup" aria-labelledby="console-shell-title" tabindex="-1" onkeydown={onShellKey}>
          {#each (['pwsh', 'ps-bash'] as ConsoleShell[]) as s (s)}
            <button
              type="button"
              role="radio"
              class="shell-row"
              aria-checked={pendingShell === s}
              tabindex={pendingShell === s ? 0 : -1}
              disabled={s === 'ps-bash' && !psBashLoaded && pendingShell !== 'ps-bash'}
              title={s === 'ps-bash' && !psBashLoaded ? `PsBash module failed to load: ${psBashError ?? 'unknown error'}` : undefined}
              data-testid={`console-shell-${s}`}
              onclick={() => (pendingShell = s)}
            >
              <span class="radio" aria-hidden="true">{pendingShell === s ? '(•)' : '( )'}</span>
              <span class="shell-title">{SHELL_NAMES[s].title}</span>
              <span class="shell-detail">{SHELL_NAMES[s].detail}</span>
            </button>
          {/each}
        </div>
      </div>
      <div class="machine-col">
        <div class="col-head">
          <span class="col-title" id="console-machine-title">Machine</span>
          <input
            class="filter"
            data-role="filter"
            data-autofocus
            placeholder="filter…"
            aria-label="Filter machines"
            bind:value={filter}
          />
        </div>
        <div class="grid" role="grid" aria-labelledby="console-machine-title">
          {#if shownMine.length > 0}<div class="group" role="presentation">In this console</div>{/if}
          {#each shownMine as m (m.hostKey)}
            {@const st = consoleStore.statusOf(m, cli)}
            {@const cancelled = st === 'failed' && consoleStore.wasCancelled(m)}
            {@const failure = st === 'failed' ? consoleStore.errorOf(m, cli) : undefined}
            <div class="row" role="row" class:pending={!pendingOther && pendingHost === m.hostKey}
              data-testid="console-machine-row" data-status={st} data-label={m.label}>
              <button
                type="button"
                class="cell main"
                role="gridcell"
                aria-label={`${m.number} ${m.label}${st === 'connecting' ? ', connecting' : cancelled ? ', connect cancelled' : st === 'failed' ? ", couldn't connect" : ''}`}
                title={failure && !cancelled ? failure : undefined}
                onclick={() => chooseMachine(m)}
              >
                <span class="num">{m.number}</span>
                {#if st === 'failed'}<span class="off">⊘</span>{/if}
                <span class="label" title={m.label}>{m.label}</span>
                <span class="state">
                  {#if st === 'connecting'}connecting…{m.home ? '' : ' · will start in ~'}{:else if cancelled}cancelled{:else if st === 'failed'}couldn't connect{:else if m.home}home{/if}
                </span>
              </button>
              {#if m.home && cli && st !== 'ready'}
                <span class="cell actions" role="gridcell" data-action>
                  <button type="button" data-action data-testid="console-machine-retry"
                    onclick={() => void desktopStore.rebindProcess(cli.id, true)}>Retry</button>
                </span>
              {:else if !m.home && st === 'connecting'}
                <span class="cell actions" role="gridcell" data-action>
                  <button type="button" data-action data-testid="console-machine-cancel"
                    title={`Stop connecting to ${m.label}. Its waiting commands fail; nothing runs elsewhere.`}
                    onclick={() => consoleStore.cancelConnect(m)}>Cancel</button>
                </span>
              {:else if !m.home && st === 'failed'}
                <span class="cell actions" role="gridcell" data-action>
                  <button type="button" data-action data-testid="console-machine-retry"
                    onclick={() => consoleStore.retry(m)}>Retry</button>
                  {#if consoleUi.canDiagnose() && consoleStore.uriOf(m)?.startsWith('workspace://')}
                    <button type="button" data-action data-testid="console-machine-test"
                      onclick={() => { const uri = consoleStore.uriOf(m); close(); if (uri) consoleUi.diagnose(uri); }}>Test connection</button>
                  {/if}
                </span>
              {/if}
              {#if !m.home}
                <span class="cell actions" role="gridcell" data-action>
                  {#if confirmClose === m}
                    <span class="confirm">Close {m.label}'s shell? Its commands leave this console.</span>
                    <button type="button" data-action onclick={() => closeMachine(m)}>Close</button>
                    <button type="button" data-action onclick={() => (confirmClose = null)}>Keep</button>
                  {:else}
                    <button type="button" data-action title={`Close ${m.label}'s shell`} aria-label={`Close ${m.label}'s shell`}
                      onclick={() => (confirmClose = m)}>✕</button>
                  {/if}
                </span>
              {/if}
            </div>
          {/each}
          {#if shownOthers.length > 0}<div class="group" role="presentation">Other machines</div>{/if}
          {#each shownOthers as o (o.kind + o.uri)}
            <div class="row" role="row" class:pending={pendingOther === o}>
              <button type="button" class="cell main" role="gridcell" onclick={() => chooseOther(o)} data-testid="console-other-row">
                <span class="num"></span>
                <span class="label" title={o.label}>{o.label}</span>
                <span class="state">{o.detail}</span>
              </button>
            </div>
          {/each}
          {#if onConnectOther}
            <div class="row" role="row">
              <button type="button" class="cell main connect" role="gridcell" onclick={() => { close(); onConnectOther?.(); }}>
                Connect to another machine…
              </button>
            </div>
          {/if}
        </div>
      </div>
    </div>
    {#if error}<div class="error" role="alert">{error}</div>{/if}
    <div class="foot">
      <span class="hint">Esc cancel</span>
      <button type="button" class="apply" data-testid="console-target-apply" disabled={busy}
        onclick={() => apply(pendingOther ? null : pendingHost, pendingShell, pendingOther)}>
        Use {pendingLabel} · {pendingShell} ↵
      </button>
    </div>
  </div>
{/if}

<style>
  .target-button {
    display: inline-flex;
    align-items: center;
    /* All of it by the text size: the bar decides by its characters what the button leaves out (leaveOut). */
    gap: calc(4 * var(--px));
    height: calc(24 * var(--px));
    padding: 0 calc(6 * var(--px));
    border: 1px solid transparent;
    border-radius: 4px;
    background: transparent;
    color: var(--fg-muted, #9aa0a6);
    font-size: calc(12 * var(--px));
    white-space: nowrap;
    cursor: pointer;
    /* In a pane narrower than the button the machine's name is cut (the tooltip has it whole): the shell and the arrow
       stay inside the bar. */
    flex-shrink: 0;
    max-width: 100%;
  }
  .target-button .machine {
    min-width: 0;
    /* A machine's name is 14 characters at most here; a name typed in the line can be any length. */
    max-width: 18ch;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .target-button.no-once .of-once,
  .target-button.no-shell .of-shell,
  /* The bar's folder line says "connecting…" or "not connected" there; the mark would cut the machine's name. */
  .target-button.no-shell .arc,
  .target-button.no-shell .off { display: none; }
  /* The narrowest bar holds the longest name and the arrow, with nothing to spare. */
  .target-button.no-shell {
    gap: calc(2 * var(--px));
    padding: 0 calc(3 * var(--px));
  }
  .target-button:hover,
  .target-button:focus-visible,
  .target-button.touch {
    border-color: var(--border, #3c4043);
  }
  .target-button.touch {
    min-height: 44px;
    margin: min(0px, calc((24 * var(--px) - 44px) / 2)) 0;
  }
  .target-button.other {
    border-color: var(--border-focus, #5f6368);
    color: var(--fg-secondary, #c4c7c5);
  }
  .target-button.once {
    border-style: dashed;
  }
  .target-button.flash {
    outline: 1px solid var(--border-focus, #5f6368);
  }
  .caret,
  .sep {
    color: var(--fg-muted, #9aa0a6);
  }
  .off {
    color: var(--state-off, #8a8f94);
  }
  .warn {
    color: var(--tx-error);
  }
  .arc {
    width: 8px;
    height: 8px;
    border: 1px solid var(--fg-faint, #6f7378);
    border-top-color: transparent;
    border-radius: 50%;
    animation: turn 1s linear infinite;
  }
  @media (prefers-reduced-motion: reduce) {
    .arc { animation: none; }
    .target-button.flash { outline: none; }
  }
  @keyframes turn {
    to { transform: rotate(360deg); }
  }

  .target-dialog {
    position: absolute;
    left: 0;
    bottom: calc(100% + 6px);
    z-index: 50;
    /* As wide as the entry it opens from, up to 700 px: at a fixed 560 px it ran past a half-width window or a split
       pane, whose edge cut off the machine list and the button that applies the choice. */
    width: min(700px, 100%);
    container-type: inline-size;
    max-height: 60vh;
    display: flex;
    flex-direction: column;
    background: var(--bg-elevated, #202124);
    border: 1px solid var(--border, #3c4043);
    border-radius: 6px;
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.4);
    font-size: calc(13 * var(--px));
    color: var(--fg-secondary, #c4c7c5);
  }
  /* A browser gives buttons and fields a font and a fixed size of their own. */
  .target-dialog button,
  .target-dialog input {
    font-family: inherit;
    font-size: inherit;
  }
  .target-dialog.down {
    bottom: auto;
    top: calc(100% + 6px);
  }
  .columns {
    display: flex;
    min-height: 0;
    flex: 1;
  }
  .shell-col {
    flex: none;
    width: min(calc(190 * var(--px)), 45%);
    padding: 8px;
    border-right: 1px solid var(--border, #3c4043);
  }
  .machine-col {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    min-height: 0;
    padding: 8px;
  }
  .col-head {
    display: flex;
    align-items: center;
    gap: 8px;
  }
  .col-title,
  .group {
    font-size: calc(11 * var(--px));
    text-transform: uppercase;
    color: var(--fg-muted, #9aa0a6);
    padding: 4px 0;
  }
  .filter {
    flex: 1;
    min-width: 0;
    background: transparent;
    border: 1px solid var(--border, #3c4043);
    border-radius: 4px;
    color: inherit;
    padding: 2px 6px;
  }
  .grid {
    overflow: auto;
    min-height: calc(6 * 32px);
  }
  .row {
    display: flex;
    align-items: center;
    min-height: 32px;
  }
  .touch .row,
  .touch .shell-row,
  .touch .cell.main,
  .touch .actions button,
  .touch .apply {
    min-height: 44px;
  }
  .row.pending {
    background: var(--bg-hover, rgba(255, 255, 255, 0.06));
    color: var(--fg-primary, #e8eaed);
  }
  .cell.main {
    flex: 1;
    min-width: 0;
    display: flex;
    align-items: center;
    gap: 8px;
    background: transparent;
    border: 0;
    color: inherit;
    text-align: left;
    padding: 4px 6px;
    cursor: pointer;
  }
  .cell.main .label {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .num {
    flex: none;
    width: calc(14 * var(--px));
    color: var(--fg-muted, #9aa0a6);
  }
  .state {
    color: var(--fg-muted, #9aa0a6);
    margin-left: auto;
    white-space: nowrap;
  }
  /* The quieter shades are too faint on the chosen row's fill. */
  .row.pending .num,
  .row.pending .state { color: inherit; }
  .actions {
    display: flex;
    flex: none;
    gap: 4px;
    opacity: 0;
  }
  .row:hover .actions,
  .row:focus-within .actions,
  .touch .actions {
    opacity: 1;
  }
  .actions button {
    background: transparent;
    border: 1px solid var(--border, #3c4043);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
  }
  .shell-row {
    display: grid;
    grid-template-columns: calc(24 * var(--px)) 1fr;
    /* Beside a shell with a longer description, the name and its line stay together. */
    align-content: start;
    width: 100%;
    min-height: 32px;
    text-align: left;
    background: transparent;
    border: 0;
    color: inherit;
    cursor: pointer;
    padding: 4px;
  }
  .shell-detail {
    grid-column: 2;
    color: var(--fg-muted, #9aa0a6);
    font-size: calc(11 * var(--px));
  }
  .error {
    padding: 4px 8px;
    color: var(--tx-error);
  }
  .foot {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: 12px;
    padding: 6px 8px;
    border-top: 1px solid var(--border, #3c4043);
  }
  .hint {
    color: var(--fg-muted, #9aa0a6);
    white-space: nowrap;
  }
  /* A narrow pane: the shells in a row above the machines, not a column that leaves them no width. */
  @container (max-width: 480px) {
    /* Taller than a short pane allows, they scroll as one; the foot with its button stays. */
    .columns { flex-direction: column; overflow-y: auto; }
    .shell-col, .machine-col { flex: none; }
    .grid { overflow: visible; }
    .shell-col { width: auto; border-right: none; border-bottom: 1px solid var(--border, #3c4043); padding-bottom: 4px; }
    .shell-col [role='radiogroup'] { display: flex; }
    .grid { min-height: calc(3 * 32px); }
  }
  .apply {
    background: var(--bg-hover, rgba(255, 255, 255, 0.08));
    border: 1px solid var(--border-focus, #5f6368);
    border-radius: 4px;
    color: inherit;
    padding: 3px 10px;
    cursor: pointer;
    min-width: 0;
    overflow-wrap: anywhere;
  }
</style>
