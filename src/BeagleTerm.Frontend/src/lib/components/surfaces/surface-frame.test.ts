import { describe, it, expect } from 'vitest';
import { frameDocument, readFrameMessage, FRAME_CSP, MAX_VALUES_BYTES } from './SurfaceFrame.svelte';

describe('frameDocument', () => {
  it('puts the policy first, before anything the program wrote', () => {
    const doc = frameDocument('<head><meta http-equiv="Content-Security-Policy" content="default-src *"></head><p>hi</p>');
    const policy = doc.indexOf(FRAME_CSP);
    expect(policy).toBeGreaterThan(0);
    expect(policy).toBeLessThan(doc.indexOf('default-src *'));
    expect(doc.indexOf('<meta http-equiv')).toBeLessThan(doc.indexOf('<script>'));
  });

  it('allows no network', () => {
    expect(FRAME_CSP).toContain("connect-src 'none'");
    expect(FRAME_CSP).toContain("default-src 'none'");
    expect(FRAME_CSP).toContain("form-action 'none'");
  });
});

describe('readFrameMessage', () => {
  it('takes an action with a clean id and object values', () => {
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'approve', values: { a: 1 } }))
      .toEqual({ type: 'action', actionId: 'approve', values: { a: 1 } });
  });

  it('refuses a dirty id, array values, oversized values and foreign shapes', () => {
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a b' })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a', values: [1] })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a', values: { v: 'x'.repeat(MAX_VALUES_BYTES) } })).toBeNull();
    expect(readFrameMessage({ type: 'action', actionId: 'a' })).toBeNull();
    expect(readFrameMessage('approve')).toBeNull();
  });

  it('takes a finite height only', () => {
    expect(readFrameMessage({ beagle: 1, type: 'height', height: 300 })).toEqual({ type: 'height', height: 300 });
    expect(readFrameMessage({ beagle: 1, type: 'height', height: Infinity })).toBeNull();
  });
});
