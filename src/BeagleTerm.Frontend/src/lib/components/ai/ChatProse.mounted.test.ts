// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount } from 'svelte';
import ChatProse from './ChatProse.svelte';
import { messageWithFiles, splitFiles } from '$lib/stores/chat-attachments.svelte';
import type { ProseMessage } from '$lib/stores/ai-chat.svelte';

let mounted: Record<string, unknown> | null = null;
afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  document.body.replaceChildren();
});

function show(message: Partial<ProseMessage>) {
  mounted = mount(ChatProse, { target: document.body, props: { message: { id: '1', role: 'user', content: '', ...message } as ProseMessage, assistantLabel: 'Claude' } });
  return document.body.querySelector<HTMLElement>('.message')!;
}

const FILES = [
  { path: '/home/dev/.state/pasted-files/ab12/shot (1).png', name: 'shot (1).png', bytes: 2048 },
  { path: 'C:\\state\\pasted-files\\cd34\\log.txt', name: 'log.txt', bytes: 3 }
];

describe('a message in the chat', () => {
  it('names the attached files, and not where they are kept', () => {
    const el = show({ content: messageWithFiles('look at this', FILES as never) });
    expect(el.querySelector('.message-content')!.textContent).not.toContain('pasted-files');
    expect([...el.querySelectorAll('.files li')].map((li) => li.textContent!.split(' ').slice(0, -2).join(' '))).toEqual(['shot (1).png', 'log.txt']);
    expect(el.querySelector('.files li')!.getAttribute('title')).toBe(FILES[0].path);
    expect(el.textContent).toContain('look at this');
  });

  it('leaves a text alone that only mentions such a list', () => {
    for (const text of ['Attached files:\nnone', 'Attached files:\n- a ("b", 1 B)\nand more', 'hello']) expect(splitFiles(text)).toBeNull();
  });

  it('points the arrows the way the header does: up is sent, down is received', () => {
    const el = show({ role: 'assistant', content: 'done', usage: { inputTokens: 1200, outputTokens: 34 } });
    expect(el.querySelector('.message-usage')!.textContent!.trim()).toMatch(/^↑1[.,]2k ↓34$/);
  });

  it('makes a failed turn stand out from the other notes', () => {
    expect(show({ role: 'system', content: 'This turn failed.', failed: true }).classList.contains('failed')).toBe(true);
  });
});
