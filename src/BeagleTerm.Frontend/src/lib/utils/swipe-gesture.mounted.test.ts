// @vitest-environment jsdom
import { describe, it, expect, afterEach } from 'vitest';
import { swipePanel, type SwipeDirection } from './swipe-gesture';

/** The action over real pointer events: a panel with a title that is its grip, and a body that scrolls. */
let destroy = () => {};
afterEach(() => {
  destroy();
  document.body.innerHTML = '';
});

function panel() {
  document.body.innerHTML = '<div id="panel"><h3 data-swipe-handle>Title</h3><p>Body</p></div>';
  const seen: SwipeDirection[] = [];
  const node = document.querySelector<HTMLElement>('#panel')!;
  destroy = swipePanel(node, { enabled: true, onSwipe: (d) => seen.push(d) }).destroy;
  return { seen, grip: node.querySelector('h3')!, body: node.querySelector('p')! };
}

/** One finger from y to y + dy over `ms`, as a touch pointer reports it. */
function drag(on: Element, dy: number, ms: number) {
  const fire = (type: string, y: number, at: number) => {
    const e = new PointerEvent(type, { bubbles: true, pointerId: 1, pointerType: 'touch', clientX: 100, clientY: y });
    Object.defineProperty(e, 'timeStamp', { value: at });
    on.dispatchEvent(e);
  };
  fire('pointerdown', 300, 1000);
  for (let i = 1; i <= 4; i++) fire('pointermove', 300 + (dy * i) / 4, 1000 + (ms * i) / 4);
  fire('pointerup', 300 + dy, 1000 + ms);
}

describe('a drag up from the grip', () => {
  it.each([80, 350, 360, 600, 2000])('is a swipe however long it takes (%i ms): nothing scrolls there', (ms) => {
    const { seen, grip } = panel();
    drag(grip, -140, ms);
    expect(seen).toEqual(['up']);
  });

  it('is nothing when it is short, or goes down', () => {
    const { seen, grip } = panel();
    drag(grip, -40, 100);
    drag(grip, 140, 100);
    expect(seen).toEqual([]);
  });

  it('is nothing in what the card opened over the screen', () => {
    const { seen, grip } = panel();
    const over = document.createElement('div');
    over.setAttribute('popover', 'manual');
    over.innerHTML = '<h3 data-swipe-handle>The page</h3>';
    grip.parentElement!.append(over);
    drag(over.firstElementChild!, -140, 80);
    expect(seen).toEqual([]);
  });

  it('from the body it is the touch handler that decides, never the pointer', () => {
    const { seen, body } = panel();
    drag(body, -140, 80);
    expect(seen).toEqual([]);
  });
});
