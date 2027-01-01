// A SQLite file is opened from its own row in the file list, asked one question, and refuses to be changed. The take
// stops if the query finds other rows, or a DELETE gets through.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, openMoving, closeUp, spotlight, typeSlow, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const count = async () => (await stackSh(`python3 -c "import sqlite3,os;print(sqlite3.connect(os.path.expanduser('~/beagle-demo/orders.db')).execute('select count(*) from orders').fetchone()[0])"`)).trim();

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ~/beagle-demo && python3 - <<'P'
import sqlite3
c = sqlite3.connect('orders.db')
c.executescript("""
create table customers(id integer primary key, name text, city text);
create table orders(id integer primary key, customer_id integer references customers(id), total real, status text, placed text);
""")
people = [('Harbor Books','Portland'),('Fern & Co','Austin'),('Night Owl Coffee','Chicago'),('Pixel Repair','Denver'),('Green Table','Seattle')]
c.executemany('insert into customers(name, city) values(?, ?)', people)
rows = [(i % 5 + 1, round(18.5 + i * 7.35 % 140, 2), 'refunded' if i in (9, 23, 31) else 'paid', f'2026-12-{i % 28 + 1:02d}') for i in range(48)]
c.executemany('insert into orders(customer_id, total, status, placed) values(?, ?, ?, ?)', rows)
c.commit()
P`);
  if (await count() !== '48') throw new Error('the database should hold 48 orders');
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  // It opens on the result: the command is typed already, Enter is the first thing that happens.
  await page.locator(sel.textarea).fill('ls');
  const out = await openMoving(page);
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).press('Enter');
  const listing = page.locator(sel.block).last();
  const file = listing.getByRole('treeitem').filter({hasText: 'orders.db'}).first();
  await file.waitFor({timeout: 10_000});
  d.mark('listed');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await file.hover();
  await d.sleep(900);
  await clickOn(page, file.locator('.more-btn'));
  const item = page.getByRole('menuitem', {name: 'Database'});
  await spotlight(page, item, {ms: 2400});
  await d.sleep(2000);
  await clickOn(page, item);
  const db = page.locator(`${ACTIVE}.database-browser`);
  await db.locator('.db-table-button', {hasText: /^orders$/}).waitFor({timeout: 15_000});
  d.mark('opened');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  const rows = db.locator('.db-result tbody tr');
  await clickOn(page, db.locator('.db-table-button', {hasText: /^orders$/}));
  await rows.first().waitFor({timeout: 10_000});
  d.mark('table');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  const sql = db.locator('textarea.db-sql');
  await clickOn(page, sql);
  await page.keyboard.press('Control+a');
  await typeSlow(page, "SELECT name, total, placed FROM orders JOIN customers ON customers.id = customer_id WHERE status = 'refunded'", {delay: 38});
  await page.keyboard.press('Control+Enter');
  await page.waitForFunction((s) => document.querySelectorAll(s).length === 3, `${ACTIVE}.db-result tbody tr`, {timeout: 10_000});
  d.mark('answer');
  const back4 = await closeUp(page, sql, {scale: 1.45, corner: 'right'});
  await n4;
  await back4();

  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(1500);
  await clickOn(page, sql);
  await page.keyboard.press('Control+a');
  await typeSlow(page, 'DELETE FROM orders', {delay: 60});
  await page.keyboard.press('Control+Enter');
  const refused = db.locator('.db-result [role="alert"]');
  await refused.waitFor({timeout: 10_000});
  if (await count() !== '48') throw new Error('the DELETE changed the database');
  d.mark('refused');
  const back5 = await closeUp(page, sql, {scale: 1.45, corner: 'right'});
  await n5;
  await back5();

  const n6 = say(d, 'n6', {wait: false});
  await page.keyboard.press('Escape');
  await db.waitFor({state: 'hidden', timeout: 5_000});
  d.mark('closed');
  await n6;
  d.mark('end');
};
