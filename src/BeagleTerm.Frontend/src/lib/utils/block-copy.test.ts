// @vitest-environment happy-dom
import { describe, it, expect, afterEach } from 'vitest';
import { bufferText, composeBlockCopy, registerCopySource } from './block-copy';

function buffer(rows: Array<[string, boolean?]>) {
  return {
    length: rows.length,
    getLine: (y: number) => {
      const [text, wrapped] = rows[y];
      return { isWrapped: !!wrapped, translateToString: (trim?: boolean) => (trim ? text.trimEnd() : text) };
    },
  };
}

describe('bufferText', () => {
  it('rejoins soft-wrapped rows and drops the blank rows below the output', () => {
    expect(bufferText(buffer([['granted anthropic  '], ['vars: ANTHRO'], ['PIC_API_KEY', true], [''], ['   ']])))
      .toBe('granted anthropic\nvars: ANTHROPIC_API_KEY');
  });
});

let root: HTMLElement | null = null;
afterEach(() => { root?.remove(); root = null; });

function block(id: string, command: string, body: string): string {
  return `<div data-execution-id="${id}">
    <div data-block-header><button class="collapse-toggle">▾</button><span class="prompt">$</span><span class="command">${command}</span><span class="badge">✓</span><button>Fullscreen</button></div>
    <div class="content">${body}</div></div>`;
}

function mountBlocks(html: string): HTMLElement {
  root = document.createElement('div');
  root.innerHTML = html;
  document.body.appendChild(root);
  return root;
}

function rangeOver(start: Node, end: Node): Range {
  const r = document.createRange();
  r.setStartBefore(start);
  r.setEndAfter(end);
  return r;
}

describe('composeBlockCopy', () => {
  it('copies each command with its terminal output, and none of the header chrome', () => {
    const el = mountBlocks(
      block('a', 'devkey approve anthropic --ttl 5h', '<div class="inline-pty"></div>') +
      block('b', 'devkey approve runpod --ttl 5h', '<div class="inline-pty"></div>'),
    );
    const [first, second] = el.querySelectorAll('.inline-pty');
    registerCopySource(first, () => 'granted anthropic\nvars: ANTHROPIC_API_KEY');
    registerCopySource(second, () => 'vars: RUNPOD_API_KEY');

    const blocks = el.querySelectorAll('[data-execution-id]');
    expect(composeBlockCopy(rangeOver(blocks[0], blocks[1]), el)).toBe(
      '$ devkey approve anthropic --ttl 5h\ngranted anthropic\nvars: ANTHROPIC_API_KEY\n' +
      '$ devkey approve runpod --ttl 5h\nvars: RUNPOD_API_KEY',
    );
  });

  it('takes the selected part of plain output at the edges of the selection', () => {
    const el = mountBlocks(block('a', 'echo hi', '<pre>one\ntwo</pre>') + block('b', 'pwd', '<pre>/home</pre>'));
    const pre = el.querySelector('pre')!;
    const r = document.createRange();
    r.setStart(pre.firstChild!, 4);
    r.setEndAfter(el.querySelectorAll('[data-execution-id]')[1]);
    expect(composeBlockCopy(r, el)).toBe('two\n$ pwd\n/home');
  });

  it('leaves a selection inside one block of plain text to the browser', () => {
    const el = mountBlocks(block('a', 'echo hi', '<pre>one\ntwo</pre>'));
    const pre = el.querySelector('pre')!;
    expect(composeBlockCopy(rangeOver(pre, pre), el)).toBeNull();
  });
});
