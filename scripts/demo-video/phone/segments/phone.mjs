// The phone: an inbox of what needs you across every terminal, answered with one tap; swipe to
// clear with Undo; a project's Summary; a terminal with zoom; the settings drawer.
import {openDesk, tile} from '../../lib/desk.mjs';
import {runCommand, installCursor} from '../../lib/beagle.mjs';
import {openPhone, phoneCaption, tap, swipe} from '../../lib/phone.mjs';

export default async (d) => {
  const {page} = d;
  // Off camera: three agents in ~/beagle-demo. One will ask permission, one finishes, one asks
  // a question through the notice queue.
  const desk = await openDesk(d);
  await runCommand(desk, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await tile(desk, 'claude --role docs "Update the README for the retry options"');
  await tile(desk, 'claude --role api "Add retry with backoff to the payments client"');
  await tile(desk, 'release-agent');

  await installCursor(page);
  const phone = await openPhone(page, `${d.env.UPSTREAM_URL}m/`,
    {title: 'Every terminal, on your phone', sub: 'What needs you comes first. Answer with one tap.'});
  await phone.getByTestId('mobile-link').and(phone.locator('[data-link="connected"]')).waitFor({timeout: 60_000});
  // Wait for the api agent's permission menu and the release agent's question to reach the inbox.
  await phone.getByTestId('mobile-one-tap-answer').first().waitFor({timeout: 90_000});
  await phone.locator('[data-testid="mobile-row"][data-kind="post"]').first().waitFor({timeout: 60_000});
  d.mark('ready');
  await d.sleep(3500);

  // One tap answers the agent's permission prompt.
  await phoneCaption(page, 'One tap answers an agent', 'The menu it is showing becomes buttons.');
  const yes = phone.getByTestId('mobile-one-tap-answer').filter({hasText: /Yes/}).first();
  await tap(page, yes);
  d.mark('one-tap');
  await d.sleep(3000);

  // A question the release agent posted, answered in place.
  await phoneCaption(page, 'Questions, answered in place', 'An agent asked which region goes first.');
  const post = phone.locator('[data-testid="mobile-row"][data-kind="post"]').first();
  // The recommendation arrives picked; tap it only if it is not.
  const eu = post.locator('.option').filter({hasText: 'EU West'}).first();
  if ((await eu.getAttribute('aria-checked')) !== 'true') await tap(page, eu);
  await d.sleep(600);
  await tap(page, post.getByRole('button', {name: /^Send$/}));
  d.mark('answered');
  await d.sleep(3000);

  // Swipe a finished item away, change your mind, Undo.
  await phoneCaption(page, 'Swipe to clear', 'With Undo, in case you did not mean it.');
  const done = phone.locator('[data-testid="mobile-row"][data-dismissible="true"]').first();
  await done.waitFor({timeout: 30_000});
  await swipe(page, done, {dx: -300, from: {x: 220, y: 30}});
  await phone.getByTestId('mobile-undo').waitFor({timeout: 5000});
  d.mark('swiped');
  await d.sleep(1500);
  await tap(page, phone.getByTestId('mobile-undo'));
  d.mark('undo');
  await d.sleep(2500);

  // Terminals by project, and a project's Summary.
  await phoneCaption(page, 'Every terminal, by project', 'And a project at a glance.');
  await tap(page, phone.getByTestId('mobile-tab-terminals'));
  await d.sleep(2000);
  // The demo repository's sheet: a tile opens in the home directory, so its terminals also list
  // under a "demo" group that has no history to summarize.
  const proj = phone.getByTestId('mobile-project-open').filter({hasText: 'beagle-demo'});
  await tap(page, (await proj.count()) ? proj.first() : phone.getByTestId('mobile-project-open').first());
  await tap(page, phone.locator('[data-testid="mobile-project-tabs-tab"][data-tab="summary"]'));
  await phone.getByTestId('mobile-project-summary').waitFor({timeout: 15_000});
  await d.sleep(900);   // the tab strip slides; mark the settled page
  d.mark('summary');
  await d.sleep(4500);
  await tap(page, phone.getByTestId('mobile-project-screen-close'));
  await d.sleep(800);

  // A terminal, readable on a phone: zoom.
  await phoneCaption(page, 'Watch any terminal', 'Zoom to read it.');
  await tap(page, phone.getByTestId('mobile-terminal-card').first());
  await phone.getByTestId('watch-screen').waitFor({timeout: 15_000});
  await d.sleep(1500);
  // Fit is ~4px for a desktop-wide terminal; A+ steps a pixel at a time from 8px. Five taps reach
  // a size a phone can read.
  for (let i = 0; i < 5; i++) { await tap(page, phone.getByTestId('watch-zoom-in')); await d.sleep(350); }
  console.log(`  phone: watch font ${await phone.getByTestId('watch-screen').getAttribute('data-font-px').catch(() => '?')}px`);
  d.mark('zoom');
  await d.sleep(2200);
  await tap(page, phone.getByTestId('watch-zoom-fit'));
  await d.sleep(1200);
  await tap(page, phone.getByTestId('terminal-back'));
  await d.sleep(800);

  // The settings drawer: quick replies are yours to edit.
  await phoneCaption(page, 'Your quick replies', 'Edit them in the settings drawer.');
  await tap(page, phone.getByTestId('mobile-menu'));
  await phone.getByTestId('mobile-drawer').waitFor({timeout: 10_000});
  d.mark('drawer');
  await d.sleep(3500);
  await tap(page, phone.getByTestId('mobile-drawer-close'));
  await d.sleep(1000);
  await desk.close();
};
