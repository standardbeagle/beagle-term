import { describe, it, expect, vi } from 'vitest';
import { checkForUpdate, takeUpdatedFlag, UPDATED_FLAG, SKIP_WAITING_MESSAGE, type UpdateEnv } from './app-update';
import { SKIP_WAITING_MESSAGE as WORKER_SKIP_WAITING_MESSAGE } from './push-notify';

function memory() {
  const m = new Map<string, string>();
  return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v), removeItem: (k: string) => void m.delete(k) };
}

function env(over: Partial<UpdateEnv> = {}) {
  const reload = vi.fn();
  const storage = memory();
  const e: UpdateEnv = {
    registration: async () => ({ waiting: null, update: async () => {} }),
    fetchShell: async () => '<script type="module" crossorigin src="/m/assets/mobile-abc.js"></script>',
    currentEntry: () => '/m/assets/mobile-abc.js',
    controllerChanged: async () => {},
    reload,
    storage,
    ...over
  };
  return { e, reload, storage };
}

describe('Refresh looks for a newer build', () => {
  it('does nothing when the host serves the build that is running', async () => {
    const { e, reload } = env();
    expect(await checkForUpdate(e)).toBe('current');
    expect(reload).not.toHaveBeenCalled();
  });

  it('reloads onto a new entry script, and the new page says "Updated" once', async () => {
    const { e, reload, storage } = env({ fetchShell: async () => '<script type="module" src="/m/assets/mobile-def.js"></script>' });
    expect(await checkForUpdate(e)).toBe('updating');
    expect(reload).toHaveBeenCalledOnce();
    expect(storage.getItem(UPDATED_FLAG)).toBe('1');
    expect(takeUpdatedFlag(storage)).toBe(true);
    expect(takeUpdatedFlag(storage)).toBe(false);
  });

  it('tells a waiting service worker to take over, then reloads', async () => {
    const postMessage = vi.fn();
    const { e, reload } = env({ registration: async () => ({ waiting: { postMessage }, update: async () => {} }) });
    expect(await checkForUpdate(e)).toBe('updating');
    expect(postMessage).toHaveBeenCalledWith({ type: SKIP_WAITING_MESSAGE });
    expect(reload).toHaveBeenCalledOnce();
  });

  it('an error page, a failed fetch or no worker proves nothing', async () => {
    for (const fetchShell of [async () => '<html>Sign in</html>', async () => null, async () => { throw new Error('offline'); }]) {
      const { e, reload } = env({ fetchShell, registration: async () => { throw new Error('no sw'); } });
      expect(await checkForUpdate(e)).toBe('current');
      expect(reload).not.toHaveBeenCalled();
    }
  });
});

describe('the skip-waiting message', () => {
  it('is the name the worker listens for (the page keeps its own copy so it shares no chunk with the worker)', () => {
    expect(SKIP_WAITING_MESSAGE).toBe(WORKER_SKIP_WAITING_MESSAGE);
  });
});
