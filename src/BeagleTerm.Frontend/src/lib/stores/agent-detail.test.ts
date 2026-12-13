import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * The agent detail view's per-desktop choices are the desktop's layout, kept by its daemon as one attachment
 * (kind `agent-detail`): written on every change, forgotten when back to the defaults, read back on restore.
 */

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));
vi.mock('./messages', () => ({ send: (...a: unknown[]) => mockSend(...a), on: () => () => {} }));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { agentDetail, parseAgentDetail, AGENT_DETAIL_KIND, MAX_STANDARD } from './agent-detail.svelte';

beforeEach(() => {
  agentDetail.reset();
  mockSend.mockClear();
});

describe('agent detail choices', () => {
  it('defaults to an expanded carousel and stretched terminals, writing nothing', () => {
    expect(agentDetail.collapsed('d1')).toBe(false);
    expect(agentDetail.stretched('d1', 'p1')).toBe(true);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('records a collapse as the desktop attachment, and forgets it when expanded again', () => {
    agentDetail.setCollapsed('d1', true);
    expect(agentDetail.collapsed('d1')).toBe(true);
    expect(agentDetail.collapsed('d2')).toBe(false);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:recordAttachment', {
      desktopId: 'd1', id: 'agent-detail:d1', kind: AGENT_DETAIL_KIND, payload: { collapsed: true, standard: [] }
    });

    agentDetail.setCollapsed('d1', false);
    expect(agentDetail.collapsed('d1')).toBe(false);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: 'agent-detail:d1' });
  });

  it('does not re-send a choice that did not change', () => {
    agentDetail.setCollapsed('d1', false);
    agentDetail.setStretched('d1', 'p1', true);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('keeps a terminal put back to the standard size alongside the collapse', () => {
    agentDetail.setCollapsed('d1', true);
    agentDetail.setStretched('d1', 'p1', false);
    expect(agentDetail.stretched('d1', 'p1')).toBe(false);
    expect(agentDetail.stretched('d1', 'p2')).toBe(true);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:recordAttachment', expect.objectContaining({
      payload: { collapsed: true, standard: ['p1'] }
    }));
    agentDetail.setStretched('d1', 'p1', true);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:recordAttachment', expect.objectContaining({
      payload: { collapsed: true, standard: [] }
    }));
  });

  it('comes back from the restored attachments — what a reload reads', () => {
    agentDetail.restore('d1', [
      { kind: 'widget', payload: {} },
      { kind: AGENT_DETAIL_KIND, payload: { collapsed: true, standard: ['p9'] } }
    ]);
    expect(agentDetail.collapsed('d1')).toBe(true);
    expect(agentDetail.stretched('d1', 'p9')).toBe(false);
    // Restore writes nothing back.
    expect(mockSend).not.toHaveBeenCalled();

    agentDetail.restore('d1', []);
    expect(agentDetail.collapsed('d1')).toBe(false);
  });

  it('reads a malformed payload as the defaults, and bounds the list', () => {
    expect(parseAgentDetail(null)).toBeNull();
    expect(parseAgentDetail({ collapsed: 'yes', standard: [1, '', 'p'] })).toEqual({ collapsed: false, standard: ['p'] });
    const many = Array.from({ length: MAX_STANDARD + 5 }, (_, i) => `p${i}`);
    expect(parseAgentDetail({ standard: many })!.standard).toHaveLength(MAX_STANDARD);
  });
});
