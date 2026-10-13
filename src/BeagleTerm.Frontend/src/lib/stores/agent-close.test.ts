import { describe, it, expect, vi, beforeEach } from 'vitest';

const sent: Array<{ type: string; payload: unknown }> = [];
const toasts: string[][] = [];
let outcome: { ok: true; value: unknown } | { ok: false; error: { message: string } };

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => sent.push({ type, payload })
}));

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: vi.fn(async () => outcome)
}));

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args) }
}));

import { closeAgentSession } from './agent-close';
import { tryRequest } from '$lib/stores/rpc';

describe('closeAgentSession', () => {
  beforeEach(() => {
    sent.length = 0;
    toasts.length = 0;
    vi.mocked(tryRequest).mockClear();
  });

  it('forgets the desktop record once the host confirmed the close', async () => {
    outcome = { ok: true, value: { sessionId: 's1' } };

    expect(await closeAgentSession('acp:close', 's1')).toBe(true);

    expect(tryRequest).toHaveBeenCalledWith('acp:close', { sessionId: 's1' });
    expect(sent).toEqual([{ type: 'desktop:forgetAttachment', payload: { id: 's1' } }]);
    expect(toasts).toHaveLength(0);
  });

  it('keeps the record and says so when the close did not happen', async () => {
    outcome = { ok: false, error: { message: 'Could not close the agent session on its host.' } };

    expect(await closeAgentSession('copilot:close', 's1')).toBe(false);

    // The record is the only thing that can bring a still-running agent back on screen.
    expect(sent).toHaveLength(0);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][1]).toContain('Could not close the agent session');
  });
});
