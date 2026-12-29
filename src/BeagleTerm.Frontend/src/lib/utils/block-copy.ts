/**
 * Copying a selection that runs across command blocks.
 *
 * The browser copies what the DOM holds, and a terminal block's output is not in the DOM: xterm draws it on a
 * canvas. A drag over a column of `acmectl approve` blocks therefore highlighted the command lines and copied
 * them with the block's chrome (the fold arrow, the ✓, the host chip, "Fullscreen") — and none of the output.
 *
 * A terminal registers how to read its own text (`registerCopySource`). When a selection touches one, or spans
 * more than one block, the copy is composed here: each block as `$ command` followed by its output, the way
 * it reads on screen. A selection inside one block's plain-text output is left to the browser.
 *
 * A finished terminal is shown as text instead (`.pty-text`, screen-text.ts) and unregisters: the DOM is its
 * source then, so a selection that takes part of it copies just that part. Its rows are one per terminal row,
 * and a break the terminal made by wrapping (`.pty-wrap`) is dropped from the copy, so a long line comes out
 * whole, as a canvas terminal's does.
 */

/** The part of an xterm buffer read here. */
export interface BufferLike {
  readonly length: number;
  getLine(y: number): { readonly isWrapped: boolean; translateToString(trimRight?: boolean): string } | undefined;
}

/** A terminal's text as it reads: soft-wrapped rows rejoined, trailing blank rows dropped. */
export function bufferText(buffer: BufferLike): string {
  const lines: string[] = [];
  for (let y = 0; y < buffer.length; y++) {
    const line = buffer.getLine(y);
    if (!line) continue;
    const text = line.translateToString(true);
    if (line.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
    else lines.push(text);
  }
  while (lines.length > 0 && lines[lines.length - 1].trim() === '') lines.pop();
  return lines.join('\n');
}

const sources = new WeakMap<Element, () => string>();

/** Lets a block element whose text is not in the DOM say what it shows. Returns the unregister. */
export function registerCopySource(el: Element, read: () => string): () => void {
  sources.set(el, read);
  return () => { if (sources.get(el) === read) sources.delete(el); };
}

/** The registered elements a range touches, under `root`. */
export function copySourcesIn(range: Range, root: Element): Element[] {
  return [...root.querySelectorAll('.inline-pty')].filter((el) => sources.has(el) && range.intersectsNode(el));
}

/** `range` narrowed to the contents of `el`. */
function clampedRange(range: Range, el: Node): Range {
  const r = el.ownerDocument!.createRange();
  r.selectNodeContents(el);
  if (range.compareBoundaryPoints(Range.START_TO_START, r) > 0) r.setStart(range.startContainer, range.startOffset);
  if (range.compareBoundaryPoints(Range.END_TO_END, r) < 0) r.setEnd(range.endContainer, range.endOffset);
  return r;
}

function clampedText(range: Range, el: Node): string {
  return clampedRange(range, el).toString();
}

/** The selected part of a finished terminal's text view, wrapped rows rejoined. */
function terminalText(range: Range, text: Element): string {
  const fragment = clampedRange(range, text).cloneContents();
  for (const wrap of fragment.querySelectorAll('.pty-wrap')) wrap.remove();
  return fragment.textContent ?? '';
}

function contentText(range: Range, node: Element): string[] {
  const read = sources.get(node);
  if (read) return [read()];
  if (node.matches('.inline-pty')) {
    // Shown as text: the selected part of it. Neither (an empty record): nothing — not its chrome.
    const textView = node.querySelector('.pty-text');
    const text = textView && range.intersectsNode(textView) ? terminalText(range, textView).replace(/\n+$/, '') : '';
    return text ? [text] : [];
  }
  // An element holding a terminal deeper down (a group wrapper) is walked; anything else is its selected text.
  if (node.querySelector('.inline-pty')) {
    return [...node.children].filter((c) => range.intersectsNode(c)).flatMap((c) => contentText(range, c));
  }
  const text = clampedText(range, node).replace(/\n+$/, '');
  return text ? [text] : [];
}

/** Whether `range` takes text from a finished terminal's text view, whose wrapped rows the browser would split. */
function touchesTextView(range: Range, block: Element): boolean {
  return [...block.querySelectorAll('.pty-text')].some((el) => range.intersectsNode(el));
}

/**
 * The text to copy for `range` over the blocks under `root`, or null to let the browser copy it: the
 * selection touches no terminal and stays within one block.
 */
export function composeBlockCopy(range: Range, root: Element): string | null {
  const blocks = [...root.querySelectorAll('[data-execution-id]')].filter((b) => range.intersectsNode(b));
  if (blocks.length === 0) return null;
  if (blocks.length === 1 && copySourcesIn(range, blocks[0]).length === 0 && !touchesTextView(range, blocks[0])) {
    return null;
  }

  const parts: string[] = [];
  for (const block of blocks) {
    const header = block.querySelector('[data-block-header]');
    const command = header?.querySelector('.command-text')?.textContent ?? '';
    if (header && range.intersectsNode(header) && command) parts.push(`$ ${command}`);
    const content = block.querySelector(':scope > .content');
    if (!content || content.classList.contains('collapsed')) continue;
    for (const child of content.children) {
      if (range.intersectsNode(child)) parts.push(...contentText(range, child));
    }
  }
  return parts.join('\n');
}
