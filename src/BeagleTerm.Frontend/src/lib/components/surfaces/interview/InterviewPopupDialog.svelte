<script lang="ts">
  /**
   * The interview popup's dialog: a modal over the window, sized to the round up to most of the
   * window, scrolling inside. Focus moves in on open, Tab stays inside (`focusTrap`), and on close it
   * goes back to the button that opened it — or that button's twin when a desktop switch rebuilt it
   * (`focus-return.ts`, by its `data-focus-key`).
   *
   * Esc, the × and a click on the backdrop close the POPUP — "not now": nothing is sent, the
   * interview keeps waiting, its drafts stay in `interviewState`. Ending it is "End interview" inside
   * it; Dismiss here removes it (the old card's ×, the emitter is told). The card draws the app (or
   * its page, when this build cannot) and answers through `surfaces.act` exactly as before.
   */
  import { onMount, tick } from 'svelte';
  import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';
  import { interviewPopup } from '$lib/stores/interview-popup.svelte';
  import { captureFocusReturn, restoreFocusReturn } from '$lib/utils/focus-return';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import SurfaceCard from '../SurfaceCard.svelte';
  import { readInterview } from './interview-model';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { matchPanelKey, isTextField } from '$lib/utils/panel-keys';

  interface Props {
    surface: Surface;
    onClose: () => void;
  }

  let { surface, onClose }: Props = $props();

  // Captured once, as the dialog opens: what to give focus back to.
  const returnTo = captureFocusReturn(interviewPopup.takeOpener());
  const restore = () => {
    restoreFocusReturn(returnTo);
  };

  let dialogEl = $state<HTMLElement | null>(null);
  let error = $state<string | null>(null);
  let destroyed = false;

  const data = $derived(readInterview(surface.data));
  const title = $derived(data.title || surface.title || 'Questions');
  const titleId = $derived(`iv-popup-title-${surface.id}`);

  /** This interview's key in the window's question round (`questionsFrom`). */
  const questionKey = $derived(`surface:${surface.ownerProcessId}:${surface.id}`);

  async function dismiss() {
    const key = questionKey;
    error = await surfaces.dismiss(surface);
    // Gone from the store: the host closes the popup, and the next question waiting opens.
    if (!error) questionsStore().advanceFrom(key);
  }

  /** Skip: answer nothing, send nothing; the next question opens, and this one waits its turn. */
  function skip() {
    const key = questionKey;
    onClose();
    questionsStore().advanceFrom(key, { skip: true });
  }

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      if (event.defaultPrevented) return;
      // The panel keys (`utils/panel-keys.ts`) this popup takes: S / Alt+S skip, Esc closes (never answers).
      // Its options and Ctrl+Enter are the interview's own (InterviewSurface).
      const active = document.activeElement;
      if (dialogEl && active && active !== document.body && !dialogEl.contains(active)) return;
      const action = matchPanelKey(event, { kind: 'question', inText: isTextField(active) });
      if (action?.type === 'skip') {
        event.preventDefault();
        event.stopPropagation();
        skip();
        return;
      }
      if (action?.type !== 'close') return;
      // Capture phase, as Settings does: a focused terminal behind, or a global binding, must not
      // take the Escape that closes this.
      event.preventDefault();
      event.stopPropagation();
      onClose();
    }
    window.addEventListener('keydown', onKey, { capture: true });
    void tick().then(() => {
      if (destroyed || !dialogEl) return;
      // Into the first answerable control, else the dialog itself (the app may still be loading).
      const first = dialogEl.querySelector<HTMLElement>('.iv-popup-body input:not([disabled]), .iv-popup-body textarea:not([disabled]), .iv-popup-body button:not([disabled])');
      // An agent's popup appears on its own: into it unless the user is typing somewhere
      // (center-focus claimDialog); opened from a click, focus is on that button and it goes in.
      centerFocus.claimDialog(first ?? dialogEl);
    });
    return () => {
      destroyed = true;
      window.removeEventListener('keydown', onKey, { capture: true });
      if (dialogEl) centerFocus.releaseDialog(dialogEl);
    };
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="iv-popup-backdrop" data-testid="interview-popup-backdrop"
  onclick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
  <div class="iv-popup" role="dialog" aria-modal="true" aria-labelledby={titleId} tabindex="-1"
    data-testid="interview-popup" data-surface-id={surface.id}
    bind:this={dialogEl} use:focusTrap={{ fallback: restore }}>
    <header>
      <h2 id={titleId}>{title}</h2>
      {#if surface.emitter?.name}<span class="emitter">{surface.emitter.name}</span>{/if}
      <span class="spacer"></span>
      <button type="button" class="dismiss" data-testid="interview-popup-skip" onclick={skip} aria-keyshortcuts="S Alt+S"
        title="Skip (S): go to the next question and come back to these after. Nothing is sent.">Skip <kbd>S</kbd></button>
      <button type="button" class="dismiss" data-testid="interview-popup-dismiss" onclick={dismiss}
        title="Remove these questions (the agent is told they were dismissed)">Dismiss</button>
      <button data-panel-close type="button" class="close" data-testid="interview-popup-close" onclick={onClose}
        aria-label="Close (the questions stay)" title="Close (Esc) — the questions stay, answer later">&#x2715;</button>
    </header>
    <div class="iv-popup-body">
      <SurfaceCard {surface} bare />
    </div>
    {#if error}<div class="error" role="alert">{error}</div>{/if}
  </div>
</div>

<style>
  .iv-popup-backdrop {
    position: fixed;
    inset: 0;
    z-index: 1000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .iv-popup {
    display: flex;
    flex-direction: column;
    width: min(880px, 94vw);
    max-height: 90vh;
    background-color: var(--surface-raised, var(--bg-primary));
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    color: var(--fg-primary);
    overflow: hidden;
  }
  .iv-popup:focus {
    outline: none;
  }
  header {
    flex: 0 0 auto;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 10px 14px;
    border-bottom: 1px solid var(--border-color);
  }
  h2 {
    margin: 0;
    font-size: 1em;
    font-weight: 600;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .emitter {
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  .spacer {
    flex: 1;
  }
  .iv-popup-body {
    flex: 1 1 auto;
    min-height: 0;
    overflow: auto;
    padding: 10px 14px 0;
  }
  button {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 3px 10px;
    font: inherit;
    font-size: calc(12 * var(--px));
    cursor: pointer;
  }
  button:hover {
    background: var(--bg-hover);
  }
  .close {
    border: none;
    background: none;
    padding: 2px 6px;
    color: var(--fg-muted);
    font-size: calc(14 * var(--px));
  }
  .error {
    padding: 4px 14px 8px;
    color: var(--accent-red, #d66);
    font-size: calc(12 * var(--px));
  }
</style>
