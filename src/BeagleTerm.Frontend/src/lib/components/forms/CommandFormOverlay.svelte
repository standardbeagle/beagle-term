<script lang="ts">
  /** The window's one command form (commandForm store), over the desktop like the other overlays. */
  import { commandForm } from '$lib/stores/command-form.svelte';
  import { prefillInput, runOnProducer } from '../object-grid/grid-client';
  import { focusTrap } from '$lib/utils/focus-trap';
  import CommandForm from './CommandForm.svelte';

  function close() { commandForm.close(); }

  async function run(line: string) {
    const { sessionManagerId: sm, line: typed } = commandForm.request ?? {};
    close();
    if (!await runOnProducer(sm, line)) return notDone(line, 'Not run');
    // The form finished the line it was opened from: left in the prompt, it would be typed over or run again.
    const { desktopStore } = await import('$lib/stores/desktop.svelte');
    if (typed && desktopStore.inputBuffer === typed) desktopStore.setInput('');
  }

  async function insert(line: string) {
    const sm = commandForm.request?.sessionManagerId;
    close();
    if (!await prefillInput(sm, line)) await notDone(line, 'Not inserted');
  }

  async function notDone(line: string, what: string) {
    const { desktopStore } = await import('$lib/stores/desktop.svelte');
    // "Run" was a command the user gave; "Insert" only fills the entry.
    const say = what === 'Not run' ? desktopStore.addCommandError : desktopStore.addSystemError;
    say(line, `${what}: the session this form was opened for is no longer connected.`);
  }

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
  }
</script>

{#if commandForm.request}
  {@const r = commandForm.request}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="cf-overlay" onkeydown={onKey} use:focusTrap>
    {#key commandForm.serial}
      <CommandForm command={r.command} line={r.line} sessionManagerId={r.sessionManagerId} onRun={run} onInsert={insert} onClose={close} />
    {/key}
  </div>
{/if}

<style>
  .cf-overlay { position: fixed; inset: 0; display: flex; align-items: flex-start; justify-content: center; padding-top: 8vh;
    background: rgba(0, 0, 0, 0.35); z-index: 900; }
</style>
