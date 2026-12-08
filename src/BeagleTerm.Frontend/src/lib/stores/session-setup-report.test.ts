import { describe, it, expect, vi, beforeEach } from 'vitest';

// The daemon reports, on every fresh sm:connect, whether the user's shell environment reached it
// and which .psbashrc the session sourced. Both gaps used to be silent: a WSL daemon whose shell
// probe timed out ran every terminal with the bare PATH, and a Windows ~/.psbashrc ran on Linux.

const { showToast } = vi.hoisted(() => ({ showToast: vi.fn() }));

vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast } }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { reportSessionSetup, resetSessionSetupReportsForTest } from './session-manager.svelte';

describe('reportSessionSetup', () => {
  beforeEach(() => {
    showToast.mockClear();
    resetSessionSetupReportsForTest();
  });

  it('says nothing when the shell reported and the rc was the host\'s own', () => {
    reportSessionSetup(
      { shellEnvironment: { status: 'ready', shell: '/bin/bash' }, psBashRc: { source: 'host' } },
      'wsl:Ubuntu'
    );
    expect(showToast).not.toHaveBeenCalled();
  });

  it('warns once per host when the shell environment failed', () => {
    const failed = {
      shellEnvironment: { status: 'failed' as const, shell: '/bin/bash', failure: 'the shell did not answer within 30s' }
    };
    reportSessionSetup(failed, 'wsl:Ubuntu');
    reportSessionSetup(failed, 'wsl:Ubuntu'); // a second desktop on the same host
    expect(showToast).toHaveBeenCalledOnce();
    const [title, message, severity] = showToast.mock.calls[0];
    expect(title).toBe('Shell profile not loaded');
    expect(message).toContain('did not answer within 30s');
    expect(severity).toBe('warning');

    reportSessionSetup(failed, 'user@box:22'); // a different host is its own report
    expect(showToast).toHaveBeenCalledTimes(2);
  });

  it('warns again after the host has since reported successfully', () => {
    const failed = { shellEnvironment: { status: 'failed' as const } };
    reportSessionSetup(failed, 'wsl:Ubuntu');
    reportSessionSetup({ shellEnvironment: { status: 'ready' } }, 'wsl:Ubuntu');
    reportSessionSetup(failed, 'wsl:Ubuntu');
    expect(showToast).toHaveBeenCalledTimes(2);
  });

  it('does not warn while the probe is still running', () => {
    reportSessionSetup({ shellEnvironment: { status: 'pending' } }, 'wsl:Ubuntu');
    expect(showToast).not.toHaveBeenCalled();
  });

  it('says once per host why the default .psbashrc was withheld', () => {
    const skipped = {
      psBashRc: { source: 'none' as const, skippedDefault: "The default .psbashrc is your Windows machine's ~/.psbashrc…" }
    };
    reportSessionSetup(skipped, 'wsl:Ubuntu');
    reportSessionSetup(skipped, 'wsl:Ubuntu');
    expect(showToast).toHaveBeenCalledOnce();
    expect(showToast.mock.calls[0][0]).toBe('Default .psbashrc not applied');
    expect(showToast.mock.calls[0][1]).toContain('Windows machine');
  });
});
