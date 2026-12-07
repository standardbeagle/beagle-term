import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/command-form.svelte', () => ({ commandForm: { open: vi.fn() } }));
vi.mock('$lib/stores/settings-dialog.svelte', () => ({ settingsDialog: { open: vi.fn() } }));
vi.mock('$lib/stores/object-preferences.svelte', () => ({ xrayEnabled: { value: true, set: vi.fn() } }));
vi.mock('$lib/stores/assist-preferences.svelte', () => ({ assistEnabled: { value: true } }));
vi.mock('./assist-tour.svelte', () => ({ assistTourControl: { start: vi.fn() } }));

import { assistHits } from './assist-search';
import { commandForm } from '$lib/stores/command-form.svelte';
import { xrayEnabled } from '$lib/stores/object-preferences.svelte';
import { assistTourControl } from './assist-tour.svelte';

function run(hit: { activate?: { to: string; run?: () => void } }) {
  if (hit.activate?.to === 'call') hit.activate.run!();
}

describe('PowerShell entries in Go to', () => {
  it('offers a typed command as a form on the active session', () => {
    const hits = assistHits('Get-Service', () => 'sm-1');
    const form = hits.find(h => h.key === 'form')!;
    expect(form.title).toBe('Open Get-Service as a form');
    run(form);
    expect(commandForm.open).toHaveBeenCalledWith({ command: 'Get-Service', sessionManagerId: 'sm-1' });
  });

  it('starts the tour and toggles the X-ray', () => {
    run(assistHits('tour', () => undefined).find(h => h.key === 'tour')!);
    expect(assistTourControl.start).toHaveBeenCalled();
    const xray = assistHits('xray', () => undefined).find(h => h.key === 'xray')!;
    expect(xray.title).toContain('turn off');
    run(xray);
    expect(xrayEnabled.set).toHaveBeenCalledWith(false);
  });

  it('offers a form only for a Verb-Noun name', () => {
    expect(assistHits('ls -la', () => undefined).find(h => h.key === 'form')).toBeUndefined();
    expect(assistHits('tour', () => undefined).find(h => h.key === 'form')).toBeUndefined();
  });
});
