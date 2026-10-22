import { describe, it, expect, beforeEach } from 'vitest';
import { processActivity } from './process-activity.svelte';

describe('processActivity', () => {
  beforeEach(() => processActivity.reset());

  it('says nothing about a process the daemon has not reported', () => {
    expect(processActivity.get('p1')).toBeUndefined();
    expect(processActivity.get(undefined)).toBeUndefined();
  });

  it('keeps the latest state with its evidence', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input', evidence: 'Do you want to proceed?' });
    expect(processActivity.get('p1')).toMatchObject({ state: 'needs-input', evidence: 'Do you want to proceed?' });
    processActivity.apply({ processId: 'p1', state: 'working' });
    expect(processActivity.get('p1')?.state).toBe('working');
    expect(processActivity.get('p1')?.evidence).toBeUndefined();
  });

  it('treats a state it does not know as no information, not as idle', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.apply({ processId: 'p1', state: 'unknown' });
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('forgets a process once the user has answered it', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.answered('p1');
    expect(processActivity.get('p1')).toBeUndefined();
  });
});
