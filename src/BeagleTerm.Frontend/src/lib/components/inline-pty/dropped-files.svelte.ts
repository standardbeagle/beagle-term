/** The files dropped or pasted here, on their way to the terminal's host. */
import { untrack } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { terminalFiles } from '$lib/stores/terminal-files.svelte';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { Waits } from './waits.svelte';
import type { Typing } from './typing.svelte';
import type { Output } from './output.svelte';

export function createDroppedFiles(block: PtyBlock, props: BlockProps, waits: Waits, typing: Typing, output: Output) {
  /** What the files dropped here are kept under: a reattached terminal knows only the process it attaches to. */
  const filesTerminal = $derived(block.processId ?? props.attachSessionId ?? null);
  /** The way to this terminal's host, which the files on their way go on asking when this component is gone. */
  function filesManager() {
    const [id, known] = [filesTerminal, block.routeManager(filesTerminal)];
    return () => (id ? processStore.getProcess(id)?.sessionManagerId ?? known ?? desktopStore.sessionManagerOfSource(id) : undefined);
  }
  const takesPaths = $derived(output.modesKnown && (waits.painted || waits.waitSlow));
  $effect(() => {
    if (!filesTerminal || !typing.boundTerminal || !takesPaths || block.exited) return;
    const [id, terminal] = [filesTerminal, typing.boundTerminal];
    return untrack(() => terminalFiles.shown(id, (text) => terminal.paste(text)));
  });

  return {
    get filesTerminal() { return filesTerminal; },
    filesManager
  };
}

export type DroppedFiles = ReturnType<typeof createDroppedFiles>;
