import { describe, expect, it } from 'vitest';
import { wayTo } from './console-live-items';

describe('wayTo', () => {
  const place = { kind: 'desktop', desktopId: 'd2', desktopName: 'web' };

  it('goes to the pane that shows it, wherever the record says it is', () => {
    expect(wayTo({ desktopId: 'd3', processId: 'p' }, place, [{ id: 'd2' }])).toEqual({ to: 'pane', desktopId: 'd3', processId: 'p' });
  });
  it('reopens its desktop when that was closed in this window', () => {
    expect(wayTo(undefined, place, [{ id: 'd1' }, { id: 'd2' }])).toEqual({ to: 'reopen', desktopId: 'd2' });
  });
  it('says where it is when this window does not have its desktop', () => {
    expect(wayTo(undefined, place, [])).toEqual({ to: 'elsewhere', name: 'web' });
    expect(wayTo(undefined, undefined, [{ id: 'd1' }])).toEqual({ to: 'elsewhere', name: 'another desktop' });
  });
});
