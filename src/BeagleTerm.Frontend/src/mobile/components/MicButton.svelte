<script lang="ts">
  /**
   * Dictate into a compose box (`speech.ts`): shown only where the browser has a recognizer; elsewhere the keyboard's
   * own dictation key is the way in. Words land in the box for the user to read — speaking never sends anything.
   */
  import { onDestroy } from 'svelte';
  import { appendDictated, recognitionCtor, startDictation, type Dictation } from '../speech';

  interface Props {
    /** The compose box's text now: dictation appends to what was there when it started. */
    value: string;
    /** The box's new text as words arrive (settled and still-changing alike). */
    onvalue: (next: string) => void;
    disabled?: boolean;
    /** Test seam: the recognizer constructor (the browser's otherwise). */
    recognizer?: ReturnType<typeof recognitionCtor>;
  }

  let { value, onvalue, disabled = false, recognizer }: Props = $props();
  // svelte-ignore state_referenced_locally
  const ctor = recognizer === undefined ? recognitionCtor() : recognizer;
  let live = $state<Dictation | null>(null);
  let problem = $state<string | null>(null);

  function toggle(): void {
    if (live) {
      live.stop();
      return;
    }
    problem = null;
    const before = value;
    let written = before;
    live = startDictation(
      {
        onText: (final, interim) => {
          // Sent or edited since: the words so far would bring back what is gone from the box, or undo the edit.
          if (value !== written) {
            live?.stop();
            return;
          }
          onvalue(appendDictated(before, [final, interim].filter(Boolean).join(' ')));
          written = value;
        },
        onEnd: (error) => {
          live = null;
          problem = error;
        }
      },
      ctor
    );
    if (!live) problem = 'Dictation is not available here. Use the keyboard’s microphone.';
  }

  onDestroy(() => live?.stop());
</script>

{#if ctor}
  <button type="button" class="mic" data-testid="mobile-mic" data-live={live ? 'true' : undefined} {disabled}
    aria-pressed={!!live} aria-label={live ? 'Stop dictating' : 'Dictate'} title={live ? 'Stop dictating' : 'Dictate'} onclick={toggle}>
    <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
      d="M12 14a3 3 0 0 0 3-3V5a3 3 0 1 0-6 0v6a3 3 0 0 0 3 3zm5-3a5 5 0 0 1-10 0H5a7 7 0 0 0 6 6.92V21h2v-3.08A7 7 0 0 0 19 11h-2z"/></svg>
  </button>
  {#if problem}<span class="visually-hidden" role="alert">{problem}</span>{/if}
{/if}

<style>
  .mic {
    flex: none;
    width: 44px;
    height: 44px;
    display: inline-grid;
    place-items: center;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
  }

  .mic[data-live] {
    background: var(--intent-error);
    border-color: var(--intent-error);
    color: var(--surface-base);
  }

  .mic:disabled {
    opacity: 0.5;
  }

  .visually-hidden {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
  }
</style>
