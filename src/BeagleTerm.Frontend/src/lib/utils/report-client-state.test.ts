import { beforeEach, describe, expect, it } from 'vitest';
import { clearDiagnostics, recordDiagnostic } from './client-diagnostics';
import { buildClientState } from './report-client-state';

describe('buildClientState', () => {
  beforeEach(() => clearDiagnostics());

  it('summarises the layout as counts and carries no names', () => {
    const s = buildClientState({
      desktops: [
        { processes: [{ type: 'pty' }, { type: 'pty' }, { type: 'claude' }] },
        { processes: [] },
      ],
      interruptions: [{ reason: 'daemon-restarted', what: 'terminal', sessionIds: ['a', 'b'] }],
      activeDesktopIndex: 1,
    });
    expect(s.layout).toEqual({ desktops: 2, active: 1, processesPerDesktop: [{ pty: 2, claude: 1 }, {}] });
    expect(s.interruptions).toEqual([{ reason: 'daemon-restarted', what: 'terminal', sessions: 2 }]);
    expect(JSON.stringify(s)).not.toContain('"a"');
  });

  it('includes the recent errors', () => {
    recordDiagnostic('console.error', 'it broke');
    const s = buildClientState({ desktops: [], interruptions: [] });
    expect((s.recentErrors as { message: string }[])[0].message).toBe('it broke');
  });
});
