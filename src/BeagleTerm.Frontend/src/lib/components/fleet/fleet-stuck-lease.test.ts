import { describe, expect, it } from 'vitest';
import type { FleetAllocation, FleetStuck } from '$lib/types/fleet';
import { stuckText, stuckTitle } from '$lib/utils/fleet-view';
import { runLabel, waitOf } from './fleet-agent-waits';

const NOW = Date.UTC(2026, 11, 24, 15, 0);
const lease = (stuck?: Partial<FleetStuck>): FleetAllocation => ({
  id: 'lease-1', machine: 'box-win', kind: 'e2e', state: 'held', source: 'lease',
  owner: { host: 'hub', processId: 'p-1', name: 'agent a' },
  ...(stuck ? { stuck: { since: NOW - 9 * 3_600_000, measured: true, stage: 'told', incident: 'sl-1', ...stuck } } : {})
});

describe('a lease that looks stuck', () => {
  it('says so, for how long, and how far its agent has been asked', () => {
    expect(stuckText(lease(), NOW)).toBe('');
    expect(stuckText(lease({}), NOW)).toMatch(/^looks stuck for 9h.* · its agent was told$/);
    expect(stuckText(lease({ stage: 'replied', reply: 'finishing', waiting: 2 }), NOW)).toMatch(/its agent replied: finishing · 2 waiting$/);
  });

  it('names who holds it, and claims only what was measured', () => {
    expect(stuckTitle(lease({ replyNote: 'waits for a deploy' }), NOW)).toMatch(/no CPU[^]*held by agent a on hub[^]*"waits for a deploy"/);
    expect(stuckTitle(lease({ measured: false }), NOW)).toMatch(/^Nothing has run on box-win since/);
  });

  it("is on its agent's row and in the why-line's facts", () => {
    expect(runLabel(lease({}))).toBe('held on box-win · looks stuck');
    expect(waitOf(lease({}))?.flag).toBe('apparently stuck');
    expect(waitOf(lease())?.flag).toBeUndefined();
  });
});
