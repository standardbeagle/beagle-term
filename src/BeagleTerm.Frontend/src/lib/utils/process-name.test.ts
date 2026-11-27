import { afterEach, describe, expect, it } from 'vitest';
import { hostNames } from '$lib/stores/host-names.svelte';
import { isHostOnlyName, processDisplayName } from './process-name';

/**
 * A remote shell tab was named by copying its host when it opened, so it disagreed with the rail
 * and no host rename could reach it. A name that is only the host's now follows the host.
 */

const BUILDHOST2 = { key: 'beagle@buildhost2:22', label: '100.64.0.2' };
const shell = (name: string, uri = 'workspace://beagle@buildhost2:22') => ({ name, type: 'powershell', source: { uri } });

afterEach(() => hostNames.reset());

describe('isHostOnlyName', () => {
  it('recognises every spelling the page wrote for the host', () => {
    for (const n of ['beagle@buildhost2:22', 'beagle@buildhost2', 'buildhost2', 'BUILDHOST2', 'Remote', '', '100.64.0.2']) {
      expect(isHostOnlyName(n, BUILDHOST2.key, BUILDHOST2.label, 'workspace://beagle@buildhost2:22')).toBe(true);
    }
  });

  it('keeps a name that says more than the host', () => {
    expect(isHostOnlyName('buildhost2 logs', BUILDHOST2.key, BUILDHOST2.label)).toBe(false);
    expect(isHostOnlyName('deploy', BUILDHOST2.key, BUILDHOST2.label)).toBe(false);
  });
});

describe('processDisplayName', () => {
  it('names a host-named shell by the host, and follows a rename of the host', () => {
    expect(processDisplayName(shell('beagle@buildhost2:22'), BUILDHOST2)).toBe('buildhost2');
    hostNames.rename(BUILDHOST2.key, 'Build box');
    expect(processDisplayName(shell('beagle@buildhost2:22'), BUILDHOST2)).toBe('Build box');
    expect(processDisplayName(shell('Remote'), BUILDHOST2)).toBe('Build box');
  });

  it("keeps the user's own name for a tile, and every local or non-shell name", () => {
    hostNames.rename(BUILDHOST2.key, 'Build box');
    expect(processDisplayName(shell('deploy'), BUILDHOST2)).toBe('deploy');
    expect(processDisplayName({ name: 'PowerShell', type: 'powershell' }, { key: 'local' })).toBe('PowerShell');
    expect(processDisplayName({ name: 'buildhost2', type: 'pty' }, BUILDHOST2)).toBe('buildhost2');
  });
});
