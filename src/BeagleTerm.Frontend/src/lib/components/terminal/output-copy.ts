/** Selecting and copying across the blocks of the output area. */
import { composeBlockCopy, copySourcesIn } from '$lib/utils/block-copy';

export function createOutputCopy(output: () => HTMLElement | undefined) {
  /** The output area's selection as one range, or null when it has none here. */
  function outputSelection(): Range | null {
    const outputContainer = output();
    const sel = document.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed || !outputContainer) return null;
    const range = sel.getRangeAt(0);
    return range.intersectsNode(outputContainer) ? range : null;
  }

  // A drag across blocks copies each command with its output, as it reads (block-copy.ts).
  function handleOutputCopy(event: ClipboardEvent) {
    const outputContainer = output();
    const range = outputSelection();
    if (!range || !outputContainer || !event.clipboardData) return;
    const text = composeBlockCopy(range, outputContainer);
    if (text === null) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', text);
  }

  // A terminal is a canvas the selection highlight cannot reach, so the ones it covers are tinted instead.
  // Transient, like the selection it mirrors.
  function markSelectedTerminals() {
    const outputContainer = output();
    if (!outputContainer) return;
    const range = outputSelection();
    const covered = new Set(range ? copySourcesIn(range, outputContainer) : []);
    for (const el of outputContainer.querySelectorAll('.inline-pty')) {
      el.classList.toggle('copy-selected', covered.has(el));
    }
  }

  return { handleOutputCopy, markSelectedTerminals };
}
