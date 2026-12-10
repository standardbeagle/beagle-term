import { describe, it, expect } from 'vitest';
import { dropPreview, dropZoneAt, splitForZone, EDGE_BAND } from './pane-drop';

const box = { left: 100, top: 50, width: 200, height: 100 };

describe('snap zones of a pane', () => {
  it('an edge band along each side, the middle inside them, nothing outside the pane', () => {
    expect(dropZoneAt(box, 105, 100)).toBe('left');
    expect(dropZoneAt(box, 295, 100)).toBe('right');
    expect(dropZoneAt(box, 200, 52)).toBe('top');
    expect(dropZoneAt(box, 200, 148)).toBe('bottom');
    expect(dropZoneAt(box, 200, 100)).toBe('center');
    expect(dropZoneAt(box, 99, 100)).toBeNull();
    expect(dropZoneAt({ ...box, width: 0 }, 100, 100)).toBeNull();
  });

  it('the bands are a fraction of each side, so a wide pane keeps a tall middle', () => {
    expect(dropZoneAt(box, 100 + 200 * (EDGE_BAND - 0.01), 100)).toBe('left');
    expect(dropZoneAt(box, 100 + 200 * (EDGE_BAND + 0.01), 100)).toBe('center');
  });

  it('a corner belongs to the nearer edge', () => {
    expect(dropZoneAt(box, 102, 60)).toBe('left'); // 1% from the left, 10% from the top
    expect(dropZoneAt(box, 120, 51)).toBe('top');
  });

  it('the preview is the half the pane takes, or all of it for a swap', () => {
    expect(dropPreview(box, 'left')).toEqual({ left: 100, top: 50, width: 100, height: 100 });
    expect(dropPreview(box, 'right')).toEqual({ left: 200, top: 50, width: 100, height: 100 });
    expect(dropPreview(box, 'top')).toEqual({ left: 100, top: 50, width: 200, height: 50 });
    expect(dropPreview(box, 'bottom')).toEqual({ left: 100, top: 100, width: 200, height: 50 });
    expect(dropPreview(box, 'center')).toEqual(box);
  });

  it('edges are tmux splits (-h / -v, -b before), the middle is no split', () => {
    expect(splitForZone('left')).toEqual({ dir: 'h', before: true });
    expect(splitForZone('right')).toEqual({ dir: 'h' });
    expect(splitForZone('top')).toEqual({ dir: 'v', before: true });
    expect(splitForZone('bottom')).toEqual({ dir: 'v' });
    expect(splitForZone('center')).toBeNull();
  });
});
