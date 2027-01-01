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

const asked = vi.hoisted(() => [] as unknown[]);
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, payload: unknown) => {
    asked.push({ method, payload });
    return { ok: true, value: { fileUrl: 'http://127.0.0.1:1/media?token=t&path=x' } };
  }
}));

import { mount, unmount } from 'svelte';
import ChatProse from './ChatProse.svelte';
import { resetThumbnailBasesForTests } from '../file-listing/file-thumbnails';
import { messageWithFiles, splitFiles } from '$lib/stores/chat-attachments.svelte';
import type { ProseMessage } from '$lib/stores/ai-chat.svelte';

let mounted: Record<string, unknown> | null = null;
afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  asked.length = 0;
  resetThumbnailBasesForTests();
  document.body.replaceChildren();
});

function show(message: Partial<ProseMessage>, props: { hostId?: string } = {}) {
  mounted = mount(ChatProse, { target: document.body, props: { message: { id: '1', role: 'user', content: '', ...message } as ProseMessage, assistantLabel: 'Claude', ...props } });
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
    expect(el.querySelectorAll('.files li')[1].getAttribute('title')).toBe(FILES[1].path);
    expect(el.textContent).toContain('look at this');
  });

  it('shows an attached picture, from the host the agent runs on, and no picture for another file', async () => {
    const el = show({ content: messageWithFiles('look', FILES as never) }, { hostId: 'sm-far' });
    await vi.waitFor(() => expect(el.querySelector('img')).not.toBeNull());
    const [picture, log] = el.querySelectorAll('.files li');
    expect(new URL(picture.querySelector('img')!.src).searchParams.get('path')).toBe(FILES[0].path);
    expect(asked).toEqual([{ method: 'view:open', payload: { path: FILES[0].path, sessionId: 'sm-far' } }]);
    expect(picture.getAttribute('title')).toBe('shot (1).png');
    expect(log.querySelector('img')).toBeNull();
  });

  it('asks for no picture that is too large, or that no upload put where attachments are', async () => {
    const el = show({ content: messageWithFiles('look', [
      { path: '/s/pasted-files/a/huge.png', name: 'huge.png', bytes: 30 * 1024 * 1024 },
      { path: '/home/dev/private.png', name: 'private.png', bytes: 2048 }
    ] as never) });
    await new Promise((done) => setTimeout(done, 20));
    expect(el.querySelectorAll('.files li')).toHaveLength(2);
    expect(el.querySelector('img')).toBeNull();
    expect(asked).toEqual([]);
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
