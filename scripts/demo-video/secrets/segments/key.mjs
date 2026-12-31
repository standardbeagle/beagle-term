// An API key leaves the shell history and goes to the one command that needs it. The key is invented
// and forecast.mjs is a stand-in that checks it was given that key. The take stops if the script
// runs without the key, does not get it through bctl, or if the key turns up in the new history line.
import {installCursor, openApp, clickOn, moveIn, spotlight, say, sel} from '../../lib/beagle.mjs';
import {closeSettings, closeUp, fill, line, see, settings, shell, shown, waitShown} from '../../lib/beats.mjs';
import {KEY, NAME, writeForecast} from '../../lib/forecast.mjs';
import {stackSh} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await writeForecast();
  await stackSh(`cat > ~/.bash_history <<'EOS'\nnpm install\nexport ${NAME}=${KEY}\nnode forecast.mjs\ngit status\nEOS`);
  await shell(page);
  // The demo shell loads no history itself; the searches are left out of it, so a search finds only what it is for.
  await line(page, "HISTIGNORE='history*'; history -c; history -r ~/.bash_history; clear", {delay: 0});

  const screen = await page.locator(sel.activePty).last().boundingBox();
  d.mark('go');
  const out = await moveIn(page, {x: screen.x, y: screen.y}, {ms: 2600});
  const n1 = say(d, 'n1', {wait: false});
  await line(page, 'history | grep KEY');
  await waitShown(page, new RegExp(`export ${NAME}=${KEY}`));
  d.mark('leaked');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await settings(page, 'Secrets');
  await clickOn(page, page.getByRole('button', {name: '+ Add secret'}));
  const form = page.locator('[data-sk-editor]');
  await fill(page, form.getByLabel('Name', {exact: false}).first(), NAME);
  await fill(page, form.getByLabel('Value', {exact: false}).first(), KEY, {delay: 25});
  const asked = form.getByRole('radio', {name: 'Only when asked'});
  await see(page, asked);
  await clickOn(page, form.getByText('Only when asked', {exact: true}));
  if (!await asked.isChecked()) throw new Error('the key is not set to Only when asked');
  d.mark('form');
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await see(page, form.getByRole('button', {name: 'Add secret'}));
  await clickOn(page, form.getByRole('button', {name: 'Add secret'}));
  const row = page.getByText(NAME, {exact: true}).first();
  await form.waitFor({state: 'detached', timeout: 15_000});
  await spotlight(page, row, {ms: 2200});
  d.mark('stored');
  await n3;
  await closeSettings(page);

  const n4 = say(d, 'n4', {wait: false});
  await line(page, 'clear', {delay: 0});
  const back = await closeUp(page);
  await line(page, 'node forecast.mjs');
  await waitShown(page, new RegExp(`${NAME} is not set`));
  d.mark('not-set');
  await n4;
  const n5 = say(d, 'n5', {wait: false});
  await line(page, `bctl secret run ${NAME} -- node forecast.mjs`);
  await waitShown(page, /Tomorrow in Chicago/);
  d.mark('forecast');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await line(page, 'history -d 2');          // last week's export
  await line(page, 'history | grep KEY');
  await waitShown(page, /\d+ +bctl secret run WEATHER_API_KEY -- node forecast\.mjs/);
  if (((await shown(page)).match(/^\s*\d+\s+\S.*KEY/gm) || []).length !== 1) throw new Error('the search found more than the new line');
  if (/export WEATHER/.test(await shown(page))) throw new Error('the old line with the key is still in the history');
  if ((await shown(page)).includes(KEY)) throw new Error('the key is on the screen after the clear');
  d.mark('clean');
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await line(page, `bctl secret run ${NAME} -- printenv ${NAME}`);
  await waitShown(page, /‹secret:WEATHER_API_KEY›/);
  if ((await shown(page)).includes(KEY)) throw new Error('the key was printed');
  d.mark('masked');
  await n7;
  await say(d, 'n8');
  await back();
  await say(d, 'n9');
  d.mark('end');
};
