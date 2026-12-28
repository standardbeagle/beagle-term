import { describe, expect, it, vi } from 'vitest';
import { mayShow, showOnDevice, shownAs } from './file-show';

const reply = (status: number, body: unknown) => new Response(status === 204 ? null : JSON.stringify(body), { status });

describe('showing a file on the phone', () => {
  it('asks the web host for the file, and gives an address on the web host itself', async () => {
    const send = vi.fn(async (path: string, _init: RequestInit) =>
      path.endsWith('/begin') ? reply(200, { id: 'vw_1', link: 'secret', name: 'clip.mp4', size: 9, type: 'video/mp4' }) : reply(204, null));
    const shown = await showOnDevice({ path: '/w/clip.mp4', sessionManagerId: 'host:a' }, send);
    expect(shown).toMatchObject({ as: 'video', url: '/api/files/view/file/secret', name: 'clip.mp4', size: 9 });
    expect(JSON.parse(send.mock.calls[0][1].body as string)).toEqual({ path: '/w/clip.mp4', sessionManagerId: 'host:a' });
    shown.close();
    shown.close();
    expect(send.mock.calls.slice(1).map(([p, i]) => [p, i.body])).toEqual([['/api/files/view/close', '{"id":"vw_1"}']]);
  });

  it.each([
    [409, { error: 'unsupported', message: 'This kind of file is not shown on this device.' }, 'unsupported', 'This kind'],
    [403, { error: 'scope' }, 'forbidden', ''],
    [401, { error: 'no-session' }, 'no-session', 'signed out']
  ])('a refusal %i keeps its code and its words', async (status, body, code, words) => {
    const failed = await showOnDevice({ path: 'x' }, async () => reply(status, body)).catch((e) => e);
    expect(failed).toMatchObject({ code });
    expect(failed.message).toContain(words);
  });

  it('a computer that cannot be reached is said to be that', async () => {
    await expect(showOnDevice({ path: 'x' }, async () => { throw new TypeError('Load failed'); })).rejects.toThrow('could not be reached');
  });

  it('asks only for what an element can show', () => {
    expect(['a.svg', 'A.MOV', 'x.html', 'x.opus'].map(mayShow)).toEqual([true, true, true, true]);
    expect(['a.ts', 'a.pdf', 'html', 'a.svg.txt'].map(mayShow)).toEqual([false, false, false, false]);
    expect(['image/svg+xml', 'video/mp4', 'audio/ogg', 'text/html'].map(shownAs)).toEqual(['image', 'video', 'audio', 'page']);
  });
});
