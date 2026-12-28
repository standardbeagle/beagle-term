<script lang="ts">
  /**
   * "Plan work": a talk with an AI about the project, in its folder on its host. A press starts it as it was started last; the arrow
   * opens the choice of the way to talk, the program, its model and effort. What starts and what the AI is told, the host decides.
   */
  import { onMount, tick } from 'svelte';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { placeMenu } from '$lib/utils/menu-placement';
  import { agentName, runsWith } from '$lib/utils/work-list';
  import { TALK_WAYS, firstOf, startable, talkAgent, type TalkChoice, type TalkOptions, type TalkWay } from '$lib/utils/project-talk';
  import { projectTalk, type TalkPlace } from '$lib/stores/project-talk.svelte';
  import StartsOn from './StartsOn.svelte';

  interface Props {
    /** Where the project is; the first is where work is added too. */
    places: readonly TalkPlace[];
  }
  let { places }: Props = $props();

  const uid = $props.id();
  /** Chosen here, for as long as the page is open. */
  let hostKey = $state<string | null>(null);
  let choice = $state.raw<TalkChoice | null>(null);
  /** What each host said it can start. */
  let known = $state.raw<Record<string, TalkOptions>>({});
  let unread = $state<string | null>(null);
  let starting = $state.raw<AbortController | null>(null);
  let error = $state<string | null>(null);
  let at = $state<{ left: number; top: number } | null>(null);
  let isOpen = $state(false);
  let split: HTMLDivElement;
  let more: HTMLButtonElement;
  let panel = $state<HTMLDivElement>();

  const place = $derived(places.find((p) => p.hostKey === hostKey) ?? places[0]);
  const options = $derived(known[`${place.hostKey} ${place.project}`] ?? null);
  const again = $derived(startable(options, projectTalk.last));
  const chosen = $derived(choice ?? again ?? (options && (firstOf(options, 'chat') ?? firstOf(options, 'terminal'))));
  const its = $derived(chosen ? talkAgent(options, chosen) : undefined);
  const agents = $derived(options?.agents.filter((a) => a.way === chosen?.way) ?? []);
  /** An agent of /acp says what it takes only once it runs. */
  const learns = $derived(chosen?.way === 'chat' && its !== undefined && !its.missing && its.models.length === 0);
  const how = (c: TalkChoice) => `${runsWith({ ...c, agent: talkAgent(options, c)?.name ?? agentName(c.agent) })}, ${c.way === 'chat' ? 'in a chat' : 'in a terminal'}`;

  async function read(p: TalkPlace) {
    const answer = await projectTalk.options(p);
    if ('value' in answer) known = { ...known, [`${p.hostKey} ${p.project}`]: answer.value };
    if (p.hostKey === place.hostKey) unread = 'error' in answer ? answer.error : null;
  }
  // Before anyone presses: the menu then opens with its choices.
  $effect(() => { if (!options) void read(place); });
  onMount(() => {
    projectTalk.load();
    return () => starting?.abort();
  });

  async function open() {
    isOpen = true;
    void read(place);
    await tick();
    put();
    panel?.querySelector<HTMLElement>('input:checked, input, select, button')?.focus({ preventScroll: true });
  }
  function put() {
    if (!panel) return;
    const [r, p] = [split.getBoundingClientRect(), panel.getBoundingClientRect()];
    // A box around it can be what a fixed one is placed by (a container's), so its own corner is measured too.
    const [x0, y0] = [p.left - (at?.left ?? 0), p.top - (at?.top ?? 0)];
    const to = placeMenu({ x: r.left, y: r.bottom + 4, width: p.width, height: p.height, viewportWidth: window.innerWidth, viewportHeight: window.innerHeight });
    at = { left: to.left - x0, top: to.top - y0 };
  }
  /** `back`: the keyboard was in it, and goes back to what opened it. */
  function close(back = true) {
    // Looking elsewhere while it starts is no Cancel.
    if (!isOpen || (!back && starting)) return;
    starting?.abort();
    [isOpen, at, error, starting] = [false, null, null, null];
    if (back) more.focus();
  }
  function onKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || !isOpen) return;
    // Only this closes, not the page behind it.
    e.preventDefault();
    e.stopPropagation();
    close();
  }
  function onLeave(e: FocusEvent) {
    const to = e.relatedTarget as Node | null;
    if (to && !panel?.contains(to) && !split.contains(to)) close(false);
  }
  function setWay(way: TalkWay) {
    if (!options || !chosen) return;
    // The same program where it can be had that way.
    choice = startable(options, { ...chosen, way }) ?? firstOf(options, way);
    error = null;
  }
  async function start(c: TalkChoice) {
    if (starting) return;
    const mine = new AbortController();
    [starting, error, choice] = [mine, null, c];
    const refused = await projectTalk.start(place, c, mine.signal);
    // Closed meanwhile: what this answers is not for the menu any more.
    if (mine.signal.aborted) return;
    starting = null;
    if (!refused) { isOpen = false; return; }
    if (!isOpen) await open();
    error = refused;
    await tick();
    put();
  }
</script>

<svelte:window onresize={() => { if (isOpen) put(); }} onpointerdown={(e) => { if (isOpen && !panel?.contains(e.target as Node) && !split.contains(e.target as Node)) close(false); }} />

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="split" bind:this={split} onkeydown={onKeydown}>
  <button type="button" class="plan-btn go" data-testid="project-talk" aria-disabled={starting !== null} title={again ? `Talk about the project with ${how(again)}` : 'Talk about the project with an AI'}
    aria-haspopup={again ? undefined : 'dialog'} aria-expanded={again ? undefined : isOpen}
    onclick={() => (again ? start(again) : isOpen ? close() : open())}>{starting ? 'Starting' : 'Plan work'}</button>
  <button type="button" class="plan-btn more" data-testid="project-talk-menu" aria-label="Choose how to plan work" title="Choose how to plan work" aria-haspopup="dialog" aria-expanded={isOpen}
    bind:this={more} onclick={() => (isOpen ? close() : open())}><span aria-hidden="true">▾</span></button>
</div>

{#if isOpen}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <div class="panel" class:placed={at} role="dialog" aria-labelledby="{uid}-title" tabindex="-1" data-testid="project-talk-panel" bind:this={panel} onkeydown={onKeydown} onfocusout={onLeave}
    style:left={`${at?.left ?? 0}px`} style:top={`${at?.top ?? 0}px`}>
    <h3 id="{uid}-title">Plan work with an AI</h3>
    {#if places.length > 1}
      <label class="host"><span>On</span>
        <select class="plan-btn" value={place.hostKey} data-testid="project-talk-host" onchange={(e) => { [hostKey, choice, unread, error] = [e.currentTarget.value, null, null, null]; }}>
          {#each places as p (p.hostKey)}<option value={p.hostKey}>{hostLabelOf(p.hostKey)}</option>{/each}
        </select>
      </label>
    {/if}
    {#if options && chosen}
      <fieldset>
        <legend class="plan-sr">Where to talk</legend>
        {#each TALK_WAYS as w (w.way)}
          <label class="way"><input type="radio" name="{uid}-way" value={w.way} checked={chosen.way === w.way} data-testid={`project-talk-${w.way}`} onchange={() => setWay(w.way)} />{w.label}</label>
        {/each}
      </fieldset>
      <div class="fields">
        <StartsOn value={chosen} takes={agents} {agents} onchange={(v) => { choice = { way: chosen.way, ...v }; error = null; }} label="AI" testId="project-talk" />
      </div>
      {#if learns}<p class="note">{its!.name} lists its models once it has run here. You can change the model in the chat.</p>{/if}
      <p class="note">{options.folder ? `It starts in ${options.folder} on ${hostInText(hostLabelOf(place.hostKey))}. It is told how the project stands, and to change nothing.` : 'The project has no folder on this host now.'}</p>
    {:else}
      <p class="note" role="status">{unread ?? 'Reading what this host can start'}</p>
    {/if}
    {#if error}<p class="error" role="alert" data-testid="project-talk-error">{error}</p>{/if}
    <footer>
      <button type="button" class="plan-btn" onclick={() => close()}>Cancel</button>
      <button type="button" class="plan-btn primary" data-testid="project-talk-start" disabled={!chosen || !its || !!its.missing || !options?.folder} aria-disabled={starting !== null}
        onclick={() => start(chosen!)}>{starting ? 'Starting' : 'Start'}</button>
    </footer>
  </div>
{/if}

<style>
  .split { display: inline-flex; }
  .go { border-start-end-radius: 0 !important; border-end-end-radius: 0 !important; }
  .more { margin-inline-start: -1px; padding-inline: 8px !important; border-start-start-radius: 0 !important; border-end-start-radius: 0 !important; }
  .panel {
    position: fixed; z-index: 1000; visibility: hidden; box-sizing: border-box; width: min(380px, calc(100vw - 16px)); max-height: calc(100vh - 16px); overflow: auto;
    display: grid; gap: 10px; padding: 14px 16px; border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-overlay); color: var(--text-primary); box-shadow: 0 8px 28px rgb(0 0 0 / 35%);
  }
  .panel.placed { visibility: visible; }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  fieldset { display: flex; flex-wrap: wrap; gap: 4px 18px; margin: 0; padding: 0; border: 0; }
  .way { display: inline-flex; align-items: center; gap: 7px; min-height: 28px; cursor: pointer; }
  .fields { display: grid; gap: 10px; }
  .host { display: grid; gap: 3px; min-width: 0; }
  .host span { font-size: 0.88em; color: var(--text-muted); }
  .host select { width: 100%; background: var(--surface-base); }
  .note, .error { margin: 0; font-size: 0.88em; overflow-wrap: anywhere; }
  .note { color: var(--text-muted); }
  .error { color: var(--tx-trouble); }
  footer { display: flex; justify-content: flex-end; gap: 8px; }
  :global([data-input-mode='touch']) .way { min-height: 44px; }
  :global([data-input-mode='touch']) .more { min-width: 44px; }
</style>
