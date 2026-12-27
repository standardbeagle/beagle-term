<script lang="ts">
  /**
   * Every service on every connected host, beside the dock and clear of the command bar: how each is doing in its own
   * words, when it last started, Show, Restart and Stop. Closing it (✕, Escape) ends nothing. One that an outside supervisor
   * runs is only shown: that supervisor starts and stops it.
   */
  import { onMount, tick } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { services, type PlacedService, type ServiceAction } from '$lib/stores/services.svelte';
  import { inTrouble, lastStartWords, recycleWords, serviceActions, servicesLine, serviceWords } from '$lib/utils/services';
  import { pressShowTerminal, showTerminal } from '$lib/stores/show-terminal';
  import { hostLabelOf } from '$lib/utils/host-name';

  interface Props {
    dock: () => DOMRect | undefined;
    onClose: () => void;
    /** Closes it too, and leaves the keyboard in the terminal that was shown. */
    onShown: () => void;
  }

  let { dock, onClose, onShown }: Props = $props();

  const LABEL: Record<ServiceAction, string> = { start: 'Start', restart: 'Restart', stop: 'Stop' };
  const manyHosts = $derived(new Set(services.list.map((s) => s.host)).size > 1 || services.list.some((s) => s.host !== 'local'));

  /** The service a press is being done for, and what the last refused one said. */
  let busy = $state<string | null>(null);
  let refused = $state<{ key: string; text: string } | null>(null);

  async function press(service: PlacedService, action: ServiceAction) {
    if (busy) return;
    // A disabled button drops the focus out of the list, and Escape with it: the list holds it meanwhile.
    const pressed = document.activeElement;
    el?.focus({ preventScroll: true });
    busy = service.key;
    refused = null;
    const why = await services.act(service, action);
    if (why) refused = { key: service.key, text: why };
    busy = null;
    await tick();
    if (document.activeElement === el && pressed instanceof HTMLElement && el?.contains(pressed)) pressed.focus({ preventScroll: true });
  }

  async function show(service: PlacedService, id: string) {
    refused = null;
    const why = await pressShowTerminal(id, () => showTerminal(id), service.name);
    if (why) refused = { key: service.key, text: why };
    else onShown();
  }

  const facts = (s: PlacedService): string => [
    lastStartWords(s), recycleWords(s), manyHosts ? hostLabelOf(s.host, s.hostLabel) : null, s.outside ? 'run by its own supervisor' : null,
  ].filter(Boolean).join(' · ');

  const GAP = 14;
  /** Room left under it for the command bar. */
  const FOOT = 84;
  const WIDTH = 460;
  /** Below this there is no room beside the dock: it takes the window's width, over the dock. */
  const LEAST = 300;
  let place = $state({ left: GAP, width: WIDTH });
  function measure() {
    const right = dock()?.left ?? window.innerWidth;
    const room = right - 2 * GAP;
    const width = room >= LEAST ? Math.min(WIDTH, room) : window.innerWidth - 2 * GAP;
    place = { width, left: room >= LEAST ? right - GAP - width : GAP };
  }

  let el = $state<HTMLElement | undefined>(undefined);
  onMount(() => {
    measure();
    el?.focus({ preventScroll: true });
    window.addEventListener('resize', measure);
    return () => window.removeEventListener('resize', measure);
  });
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  use:portal
  class="services-panel"
  data-testid="services-panel"
  role="dialog"
  aria-label="Services"
  tabindex="-1"
  style:left="{place.left}px"
  style:width="{place.width}px"
  style:bottom="{FOOT}px"
  style:max-height="calc(100vh - {FOOT + 2 * GAP}px)"
  bind:this={el}
  onkeydown={(e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onClose(); } }}
>
  <header>
    <span class="title">{servicesLine(services.list)}</span>
    <button data-panel-close type="button" class="close" onclick={onClose} aria-label="Close the services" data-testid="services-close">✕</button>
  </header>
  <ul>
    {#each services.list as s (s.key)}
      <li data-testid="service-row" data-name={s.name} data-state={s.state}>
        <div class="what">
          <span class="name" title={s.about ?? s.command}>{s.name}</span>
          <span class="state" class:trouble={inTrouble(s)} data-testid="service-state">{serviceWords(s)}</span>
          {#if facts(s)}<span class="facts" data-testid="service-facts">{facts(s)}</span>{/if}
          {#if inTrouble(s) && s.lastError}<span class="facts">{s.lastError}</span>{/if}
          {#if refused?.key === s.key}<span class="refused" role="alert">{refused.text}</span>{/if}
        </div>
        {#if s.processId}
          {@const id = s.processId}
          <button type="button" data-testid="service-show" aria-label="Show the terminal of {s.name}" onclick={() => void show(s, id)}>Show</button>
        {/if}
        {#each serviceActions(s) as action (action)}
          <button type="button" disabled={busy !== null} data-testid="service-{action}" aria-label="{LABEL[action]} {s.name}"
            onclick={() => void press(s, action)}>{LABEL[action]}</button>
        {/each}
      </li>
    {:else}
      <li class="none">No services are left.</li>
    {/each}
  </ul>
</div>

<style>
  .services-panel {
    position: fixed;
    z-index: 900;
    display: flex;
    flex-direction: column;
    border: 1px solid var(--border-strong, var(--border-color));
    border-radius: 10px;
    background: var(--bg-primary);
    color: var(--text-primary);
    box-shadow: 0 12px 36px rgba(0, 0, 0, 0.35);
    overflow: hidden;
  }

  .services-panel:focus-visible { outline: 2px solid var(--accent, #4a9eff); outline-offset: -2px; }

  header {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
    background: var(--bg-secondary);
  }

  .title { flex: 1; min-width: 0; font-weight: 650; }

  ul { list-style: none; margin: 0; padding: 0; min-height: 0; overflow-y: auto; }

  li {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 8px 12px;
    border-top: 1px solid var(--border-color);
  }

  li:first-child { border-top: none; }
  .none { color: var(--text-muted); }

  .what { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 1px; overflow-wrap: anywhere; }
  .name { font-weight: 600; }
  .state, .facts, .refused { font-size: var(--fs-meta); }
  .state, .facts { color: var(--text-muted); }
  .state.trouble, .refused { color: var(--st-error); }

  button {
    flex: none;
    min-width: 28px;
    height: 28px;
    padding: 0 10px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-primary);
    color: inherit;
    font: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
  }

  button:hover:not(:disabled) { background: var(--bg-hover, var(--bg-tertiary)); }
  button:focus-visible { outline: 2px solid var(--accent, #4a9eff); outline-offset: 1px; }
  button:disabled { opacity: 0.55; cursor: default; }
  .close { padding: 0; }
</style>
