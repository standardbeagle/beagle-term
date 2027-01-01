// A chart a script drew is looked at in the terminal it runs in, and is still there after the window reloads. The take
// stops if no picture is on the screen, before or after.
import {ACTIVE, installCursor, openApp, runCommand, appMenu, clickOn, moveIn, openMoving, openTile, spotlight, waitForPty, waitScreen, focusPty, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const DIR = '/home/demo/beagle-demo';

/** Pixels drawn on the image layer of the terminal in front: text never paints there. */
const picture = (page) => page.waitForFunction((s) => [...document.querySelectorAll(s)].some((c) => {
  if (!c.width || !c.height) return false;
  const px = c.getContext('2d').getImageData(0, 0, c.width, c.height).data;
  let n = 0;
  for (let i = 3; i < px.length; i += 400) if (px[i]) n++;
  return n > 200;
}), `${ACTIVE}canvas.xterm-image-layer`, {timeout: 30_000});

/** The chart is at the bottom of the terminal, from its left edge. */
const toChart = async (page) => {
  const t = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  return moveIn(page, {x: t.x, y: t.y + t.height}, {scale: 1.3, ms: 1800});
};

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ${DIR} && cat > night.csv <<'C'
hour,ms
18,92
19,97
20,101
21,94
22,99
23,96
0,91
1,98
2,610
3,742
4,655
5,95
C
cat > chart.py <<'P'
"""Draws a night's response times as chart.png."""
import struct, sys, zlib
W, H = 720, 300
night = [line.split(',') for line in open(sys.argv[1]).read().split()[1:]]
ms = [int(v) for _, v in night]
px = [bytearray((24, 28, 38) * W) for _ in range(H)]
def box(x0, y0, x1, y1, c):
    for y in range(y0, y1):
        px[y][x0 * 3:x1 * 3] = bytes(c) * (x1 - x0)
for i in range(1, 5):
    box(20, H - 20 - i * 62, W - 20, H - 19 - i * 62, (58, 66, 84))
for i, v in enumerate(ms):
    x = 64 + i * 53
    box(x, H - 20 - v * 250 // 800, x + 40, H - 20, (240, 110, 90) if v > 300 else (90, 170, 240))
digits = {'0': (7,5,5,5,7), '1': (2,6,2,2,7), '2': (7,1,7,4,7), '4': (5,5,7,1,1), '6': (7,4,7,5,7), '8': (7,5,7,5,7), ':': (0,2,0,2,0)}
def text(x, y, t):
    for ch in t:
        for r, bits in enumerate(digits[ch]):
            for c in range(3):
                if bits >> (2 - c) & 1:
                    box(x + c * 3, y + r * 3, x + c * 3 + 3, y + r * 3 + 3, (190, 200, 220))
        x += 12
for i in (1, 2, 3):
    text(24, H - 36 - i * 62, str(i * 200))
for i in range(0, 12, 2):
    text(58 + i * 53, H - 17, night[i][0].zfill(2) + ':00')
raw = b''.join(b'\\0' + bytes(r) for r in px)
def chunk(t, d):
    return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d))
open('chart.png', 'wb').write(b'\\x89PNG\\r\\n\\x1a\\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', W, H, 8, 2, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(raw)) + chunk(b'IEND', b''))
print('wrote chart.png')
P`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);
  await openTile(page, 'bash', [], DIR);
  await waitForPty(page);
  await waitScreen(page, /\$/);
  await focusPty(page);

  const at = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  await page.mouse.move(at.x + at.width * 0.85, at.y + at.height * 0.9);   // off the text
  await page.keyboard.type('cat night.csv');   // what was measured is on the screen when the film opens
  await page.keyboard.press('Enter');
  await waitScreen(page, /3,742/);
  await page.keyboard.type('python3 chart.py night.csv');
  const out = await openMoving(page, {at, scale: 1.5});
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(1500);
  await page.keyboard.press('Enter');
  await waitScreen(page, /wrote chart\.png/);
  d.mark('wrote');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await page.keyboard.type('chafa -f sixel chart.png', {delay: 60});
  await page.keyboard.press('Enter');
  await picture(page);
  await out();
  d.mark('picture');
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  const away = await toChart(page);
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await away(1500);
  await d.sleep(2400);
  await appMenu(page, null, {show: 400});
  const again = page.getByTestId('app-menu-list').getByText('Reload the window');
  await spotlight(page, again, {ms: 2400});
  await page.evaluate(() => { history.replaceState(null, '', location.pathname); window.__before = true; });
  await n4;   // the question first, then the answer
  await clickOn(page, again);
  d.mark('reloading');
  await page.waitForFunction(() => !window.__before && document.readyState === 'complete', null, {timeout: 60_000});
  await page.locator(sel.newDesktop).first().waitFor({timeout: 60_000});
  await waitForPty(page);
  await picture(page);
  d.mark('restored');
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(1200);
  await toChart(page);
  await n5;
  d.mark('end');
};
