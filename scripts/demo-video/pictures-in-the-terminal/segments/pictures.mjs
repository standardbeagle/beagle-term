// Six page screenshots are looked at in the file list itself, the broken one is opened with a click, and gnuplot draws
// a chart in a terminal without saving one. The take stops if a preview does not load, or if no picture is on the
// terminal's screen.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, moveIn, openMoving, openTile, spotlight, waitForPty, waitScreen, focusPty, closeUp, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh, bridgeLoopback} from '../../lib/stack.mjs';

const DIR = '/home/demo/beagle-demo';
const PAGES = ['account', 'cart', 'checkout', 'home', 'product', 'search'];

/** Pixels drawn on the image layer of the terminal in front: text never paints there. */
const picture = (page) => page.waitForFunction((s) => [...document.querySelectorAll(s)].some((c) => {
  if (!c.width || !c.height) return false;
  const px = c.getContext('2d').getImageData(0, 0, c.width, c.height).data;
  let n = 0;
  for (let i = 3; i < px.length; i += 400) if (px[i]) n++;
  return n > 200;
}), `${ACTIVE}canvas.xterm-image-layer`, {timeout: 30_000});

/** The chart with the command that drew it: both stay whole. */
const toChart = async (page) => {
  const t = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  return moveIn(page, {x: t.x, y: t.y}, {scale: 1.12, ms: 2400});
};

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ${DIR} && mkdir -p screenshots && python3 - <<'P'
from PIL import Image, ImageDraw, ImageFont
W, H = 960, 640
F = lambda n: ImageFont.load_default(n)
INK, SOFT, LINE, GREEN = '#22303c', '#8a97a3', '#d5dce2', '#1f9d61'
def page(name, draw):
    im = Image.new('RGB', (W, H), '#f6f8fa'); d = ImageDraw.Draw(im)
    d.rectangle((0, 0, W, 84), fill='#27476e'); d.text((36, 22), 'Corner Shop', font=F(34), fill='white')
    draw(d); im.save(f'screenshots/{name}.png')
def head(d, t): d.text((60, 116), t, font=F(46), fill=INK)
def cards(d, cols, rows, y, h, tints):
    w = (W - 120 - (cols - 1) * 24) // cols
    for i in range(cols * rows):
        x = 60 + i % cols * (w + 24); yy = y + i // cols * (h + 24)
        d.rounded_rectangle((x, yy, x + w, yy + h), 12, fill='white', outline=LINE, width=2)
        d.rounded_rectangle((x + 14, yy + 14, x + w - 14, yy + h - 50), 8, fill=tints[i % len(tints)])
        d.rectangle((x + 14, yy + h - 34, x + w * 2 // 3, yy + h - 20), fill=SOFT)
T = ['#f2b880', '#9cc5a1', '#8fb8de', '#d9a5b3', '#c9b6e4', '#f4d58d']
def home(d):
    d.rounded_rectangle((60, 116, W - 60, 330), 16, fill='#f2b880'); d.text((96, 190), 'Winter sale', font=F(60), fill=INK)
    cards(d, 3, 1, 360, 230, T[1:])
def search(d):
    d.rounded_rectangle((60, 116, W - 60, 176), 30, fill='white', outline=LINE, width=3); d.text((90, 128), 'mug', font=F(32), fill=INK)
    cards(d, 4, 2, 206, 190, T)
def product(d):
    d.rounded_rectangle((60, 116, 460, 580), 16, fill='#8fb8de'); d.text((500, 126), 'Blue mug', font=F(50), fill=INK); d.text((500, 200), '$18.00', font=F(40), fill=GREEN)
    for i in range(4): d.rectangle((500, 290 + i * 36, 860 - i % 2 * 80, 306 + i * 36), fill=LINE)
    d.rounded_rectangle((500, 490, 800, 570), 12, fill=GREEN); d.text((552, 508), 'Add to cart', font=F(36), fill='white')
def rows(d, y, items):
    for i, (a, b) in enumerate(items):
        d.rounded_rectangle((60, y + i * 92, W - 60, y + 76 + i * 92), 10, fill='white', outline=LINE, width=2)
        d.text((90, y + 18 + i * 92), a, font=F(32), fill=INK); d.text((W - 210, y + 18 + i * 92), b, font=F(32), fill=INK)
def cart(d): head(d, 'Your cart'); rows(d, 200, [('Blue mug', '$18.00'), ('Tea towel', '$9.50'), ('Coffee beans', '$14.00')]); d.rounded_rectangle((W - 320, 520, W - 60, 596), 12, fill=GREEN); d.text((W - 262, 536), 'Check out', font=F(34), fill='white')
def account(d): head(d, 'Your account'); rows(d, 200, [('Order 1042', 'shipped'), ('Order 1017', 'arrived'), ('Order 988', 'arrived'), ('Order 951', 'arrived')])
def checkout(d):
    head(d, 'Checkout'); rows(d, 200, [('Items', '$41.50'), ('Shipping', '$5.00')])
    d.rounded_rectangle((60, 400, W - 60, 500), 10, fill='white', outline=LINE, width=2); d.text((90, 420), 'Total', font=F(46), fill=INK); d.text((W - 250, 420), '$46.50', font=F(46), fill=INK)
    d.rounded_rectangle((230, 380, W - 90, 530), 16, fill=GREEN); d.text((470, 420), 'Pay now', font=F(58), fill='white')
for n, f in dict(account=account, cart=cart, checkout=checkout, home=home, product=product, search=search).items(): page(n, f)
P
cat > load.txt <<'T'
account 0.31
cart 0.38
checkout 2.41
home 0.22
product 0.35
search 0.44
T
cat > load.gp <<'G'
set terminal sixelgd scroll truecolor size 900,360 font "DejaVuSans,15" background rgb "#181c26"
set border 1 lc rgb "#8a97a3"; set tics textcolor rgb "#d5dce2" nomirror; set title "load time in seconds" textcolor rgb "#d5dce2"
set boxwidth 0.7; set style fill solid; set yrange [0:2.8]; unset key; set xtics scale 0
plot "load.txt" using 0:2:($2 > 1 ? 0xf06e5a : 0x5aaaf0):xtic(1) with boxes lc rgb variable, \
     "" using 0:2:(sprintf("%.2f", $2)) with labels offset 0,0.8 textcolor rgb "#d5dce2"
G`);
  await bridgeLoopback(page);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  await page.locator(sel.textarea).fill('ls screenshots');
  const out = await openMoving(page);
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).press('Enter');
  const listing = page.locator(sel.block).last();
  const tiles = listing.locator('[data-file-mode-button="tiles"]');
  await tiles.waitFor({timeout: 10_000});
  d.mark('listed');
  await d.sleep(2600);   // the picture keeps moving over the bare list of names
  await out();
  await spotlight(page, tiles, {ms: 1500});
  await d.sleep(900);
  await clickOn(page, tiles);
  // Every PNG shows its own picture: nothing is left on its plain icon.
  await page.waitForFunction((n) => [...document.querySelectorAll('.desktop-content:not(.hidden) .tile-art img')]
    .filter((i) => i.complete && i.naturalWidth === 960).length === n, PAGES.length, {timeout: 15_000});
  d.mark('tiles');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  const broken = listing.locator('[data-file-id]').filter({hasText: 'checkout.png'}).first();
  await broken.hover();
  // Resting on it opens its card, with the picture larger. The zoom comes after: a card placed while the page is zoomed
  // lands on top of the tile.
  const card = page.getByTestId('file-peek').getByText('960 × 640');
  await card.waitFor({timeout: 5_000});
  await d.sleep(600);
  const back = await closeUp(page, broken, {scale: 1.4});   // more would push the card's picture under the captions
  d.mark('odd');
  await n2;
  await back();

  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, broken);
  const viewer = page.getByTestId('media-viewer');
  await viewer.waitFor({timeout: 10_000});
  await page.waitForFunction(() => document.querySelector('[data-testid="media-viewer"] img')?.naturalWidth === 960, null, {timeout: 10_000});
  d.mark('viewer');
  await n3;
  await page.keyboard.press('Escape');
  await viewer.waitFor({state: 'hidden', timeout: 5_000});
  await d.sleep(500);

  await openTile(page, 'bash', [], DIR);
  await waitForPty(page);
  await waitScreen(page, /\$/);
  await focusPty(page);
  const at = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  await page.mouse.move(at.x + at.width * 0.95, at.y + at.height * 0.95);   // off the text
  const n4 = say(d, 'n4', {wait: false});
  await page.keyboard.type('gnuplot load.gp', {delay: 70});
  await page.keyboard.press('Enter');
  await picture(page);
  d.mark('chart');
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await toChart(page);
  await n5;
  d.mark('end');
};
