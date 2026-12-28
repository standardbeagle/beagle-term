import { describe, it, expect } from 'vitest';
import { createPromptCacheStore } from './prompt-cache.svelte';
import { promptCacheText, restedText } from '$lib/utils/prompt-cache-note';

const HOUR = 3_600_000;
const agent = (extra: Record<string, unknown> = {}) => ({
  agentId: 'p1', working: false, state: 'lapsed', repliedAt: 1000, warmUntil: 2000, contextTokens: 180_000, warns: true, ...extra
});

describe('prompt cache store', () => {
  it('takes each push for the whole of its host', () => {
    const store = createPromptCacheStore(() => 5000);
    store.apply({ daemonInstanceId: 'a', now: 5000, agents: [agent()] });
    store.apply({ daemonInstanceId: 'b', now: 5000, agents: [agent({ agentId: 'p2' })] });
    expect(store.of('p1')?.contextTokens).toBe(180_000);
    store.apply({ daemonInstanceId: 'a', now: 5000, agents: [] });
    expect(store.of('p1')).toBeUndefined();
    expect(store.of('p2')).toBeDefined();
    expect(store.of(null)).toBeUndefined();
  });

  it('reads the times by the host’s clock', () => {
    const store = createPromptCacheStore(() => 100_000);
    store.apply({ daemonInstanceId: 'a', now: 40_000, agents: [agent()] });
    expect(store.of('p1')).toMatchObject({ repliedAt: 61_000, warmUntil: 62_000 });
  });

  it('drops what a host’s earlier session server said, and what a host that is gone said', () => {
    const store = createPromptCacheStore(() => 0);
    store.listed('box', { daemonInstanceId: 'old', agents: [agent()] });
    store.listed('box', { daemonInstanceId: 'new', agents: [agent({ agentId: 'p2' })] });
    expect(store.of('p1')).toBeUndefined();
    store.forgetHost('box');
    expect(store.of('p2')).toBeUndefined();
  });

  it('takes nothing it cannot read', () => {
    const store = createPromptCacheStore(() => 0);
    store.apply({ daemonInstanceId: 'a', agents: [null, agent({ state: 'warm' }), agent({ warns: false }), agent({ repliedAt: 'x' })] });
    store.apply({ agents: [agent()] });
    expect(store.of('p1')).toBeUndefined();
  });
});

describe('the line', () => {
  const record = { agentId: 'p1', working: false, state: 'lapsed' as const, repliedAt: 0, warmUntil: HOUR, contextTokens: 180_000 as number | null };

  it('says the rest and what is read again', () =>
    expect(promptCacheText(record, 3 * HOUR + 5)).toBe('Paused 3 h. Answering re-reads about 180k tokens.'));
  it('leaves out a size nobody reported', () =>
    expect(promptCacheText({ ...record, contextTokens: null }, 3 * HOUR)).toBe('Paused 3 h, its cache has probably lapsed.'));
  it('says until when an answer is cheap', () =>
    expect(promptCacheText({ ...record, state: 'lapsing' }, HOUR / 2)).toMatch(/^Answering is cheap until .+\. After that it re-reads about 180k tokens\.$/));
  it('rests in whole units', () =>
    expect([restedText(0), restedText(59 * 60_000), restedText(47 * HOUR), restedText(50 * HOUR)]).toEqual(['1 min', '59 min', '47 h', '2 days']));
});
