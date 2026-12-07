import { describe, it, expect } from 'vitest';
import { DRAWER_TRIGGER_PX, DRAWER_ZONE_PX, drawerDragCloses, drawerDragOpens, drawerSwipeMayStart } from './edge-drawer';
import { EDGE_PX } from './swipe-dismiss';
import { tabAt } from './swipe-tabs';

describe('the settings drawer’s edge swipe', () => {
  it('never starts in the band Android’s back gesture owns, only just inside it', () => {
    expect(drawerSwipeMayStart(0)).toBe(false);
    expect(drawerSwipeMayStart(EDGE_PX - 1)).toBe(false);
    expect(drawerSwipeMayStart(EDGE_PX)).toBe(true);
    expect(drawerSwipeMayStart(EDGE_PX + DRAWER_ZONE_PX)).toBe(true);
    expect(drawerSwipeMayStart(EDGE_PX + DRAWER_ZONE_PX + 1)).toBe(false);
  });

  it('opens on a mostly sideways drag right past the trigger, and closes on one left', () => {
    expect(drawerDragOpens(DRAWER_TRIGGER_PX, 10)).toBe(true);
    expect(drawerDragOpens(DRAWER_TRIGGER_PX - 1, 0)).toBe(false);
    expect(drawerDragOpens(DRAWER_TRIGGER_PX, DRAWER_TRIGGER_PX)).toBe(false);
    expect(drawerDragCloses(-DRAWER_TRIGGER_PX, 0)).toBe(true);
    expect(drawerDragCloses(DRAWER_TRIGGER_PX, 0)).toBe(false);
  });
});

describe('swipeable tabs', () => {
  it('name the panel that fills most of the track', () => {
    expect(tabAt(0, 400, 3)).toBe(0);
    expect(tabAt(199, 400, 3)).toBe(0);
    expect(tabAt(201, 400, 3)).toBe(1);
    expect(tabAt(5000, 400, 3)).toBe(2);
    expect(tabAt(100, 0, 3)).toBe(0);
  });
});
