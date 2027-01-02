/** The window's side panels: the file tree, the environment, the modules and the forwarded ports. */
import { untrack } from 'svelte';
import { fileTreeReveal } from './file-tree-reveal.svelte';

const PANELS = ['files', 'env', 'modules', 'ports'] as const;
type SidePanel = typeof PANELS[number];
export type SidePanels = ReturnType<typeof createSidePanels>;

/** Call during component initialization. */
export function createSidePanels() {
  const open = $state<Record<SidePanel, boolean>>({ files: false, env: false, modules: false, ports: false });
  /** In the order they were opened: in a narrow window they lie over each other, the last one in front. */
  let order = $state<SidePanel[]>([]);
  const raise = (p: SidePanel) => { order = [...untrack(() => order).filter((x) => x !== p), p]; };
  for (const p of PANELS) $effect(() => { if (open[p]) raise(p); });
  // "Reveal in file tree" (a terminal link's menu) shows the tree; the tree then opens its way to the file.
  $effect(() => {
    // Raised also when it is open already: another panel may lie over it.
    if (fileTreeReveal.current) { open.files = true; raise('files'); }
  });

  return {
    isOpen: (p: SidePanel) => open[p],
    layer: (p: SidePanel) => Math.max(0, order.indexOf(p)),
    toggle(p: SidePanel) { open[p] = !open[p]; },
    close(p: SidePanel) { open[p] = false; },
    /** Opens it, in front of the others also when it is open already. */
    show(p: SidePanel) { open[p] = true; raise(p); }
  };
}
