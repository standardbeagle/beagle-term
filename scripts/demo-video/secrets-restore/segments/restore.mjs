// Two invented keys go from one computer to another with a backup file and the recovery key.
// "Another computer" is the same machine with BeagleTerm's data put aside (freshComputer), which the
// slate says. The take stops if the new vault is not empty, or if the restored key is not the same key.
import {installCursor, openApp, clickOn, moveIn, spotlight, say} from '../../lib/beagle.mjs';
import {closeSettings, closeUp, fill, line, see, settings, shell, waitShown} from '../../lib/beats.mjs';
import {KEY, NAME, writeForecast} from '../../lib/forecast.mjs';
import {freshComputer, stackSh} from '../../lib/stack.mjs';
import {slate} from '../../lib/slate.mjs';

export default async (d, {slate: words}) => {
  const {page} = d;
  const id = (t) => page.getByTestId(t);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await writeForecast();
  const folder = (await stackSh('mkdir -p ~/Synced && cd ~/Synced && pwd')).trim();
  await settings(page, 'Secrets');
  for (const [name, value] of [[NAME, KEY], ['MAPS_API_KEY', 'demo-invented-map-key-0042']]) {
    await page.getByRole('button', {name: '+ Add secret'}).click();
    const form = page.locator('[data-sk-editor]');
    await form.getByLabel('Name', {exact: false}).first().fill(name);
    await form.getByLabel('Value', {exact: false}).first().fill(value);
    await form.getByText('Only when asked', {exact: true}).click();
    await form.getByRole('button', {name: 'Add secret'}).click();
    await form.waitFor({state: 'detached'});
  }
  const list = page.getByText(NAME, {exact: true}).first();
  const at = await list.boundingBox();

  d.mark('go');
  const out = await moveIn(page, {x: at.x, y: at.y}, {ms: 2600, scale: 1.5});
  await say(d, 'n1');
  await out();
  const n2 = say(d, 'n2', {wait: false});
  await see(page, id('recovery-setup'));
  await clickOn(page, id('recovery-setup'));
  await id('recovery-key').waitFor();
  await see(page, id('recovery-key'));
  d.mark('recovery-key');
  const recovery = (await id('recovery-key').innerText()).trim();
  await spotlight(page, id('recovery-key'), {ms: 2600});
  await d.sleep(2200);
  await see(page, id('recovery-confirm-input'));
  await fill(page, id('recovery-confirm-input'), recovery.split(/[-\s]+/).pop(), {delay: 90});
  await clickOn(page, id('recovery-confirm'));
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await see(page, id('backup-folder'));
  await fill(page, id('backup-folder'), folder);
  await clickOn(page, id('backup-folder-save'));
  await page.getByText(/Last good backup just now/).waitFor({timeout: 20_000});
  d.mark('backed-up');
  await spotlight(page, page.getByText(/Last good backup just now/), {ms: 2400});
  const file = (await stackSh('ls ~/Synced/*.btbackup')).trim().split('\n').pop();
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await slate(page, words.title, words.sub);
  d.mark('slate');
  await freshComputer();
  await d.sleep(4200);
  d.mark('opening');
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await settings(page, 'Secrets');
  await id('secrets-empty-restore').waitFor();
  if (await page.getByText(NAME, {exact: true}).count()) throw new Error('the new computer already has the key');
  d.mark('empty');
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await clickOn(page, id('secrets-empty-restore'));
  await fill(page, id('restore-path'), file, {delay: 12});
  await fill(page, id('restore-key'), recovery, {delay: 12});
  d.mark('both');
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  await see(page, id('restore-check'));
  await clickOn(page, id('restore-check'));
  await id('restore-from').waitFor();
  await see(page, id('restore-from'));
  d.mark('opened');
  await spotlight(page, id('restore-from'), {ms: 2400});
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await see(page, id('restore-confirm'));
  await clickOn(page, id('restore-confirm'));
  await id('restore-done').waitFor();
  await see(page, page.getByText(NAME, {exact: true}).first());
  d.mark('restored');
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await closeSettings(page);
  await shell(page);
  await closeUp(page);
  await line(page, `bctl secret run ${NAME} -- node forecast.mjs`);
  await waitShown(page, /Tomorrow in Chicago/);
  d.mark('same-key');
  await n8;
  await say(d, 'n9');
  await say(d, 'n10');
  d.mark('end');
};
