// Pipeline X-ray: every multi-stage pipeline gets a strip of its stages, with how many objects
// each passed on; click a stage to see its objects' shape. The detail says rows the next stage
// dropped are struck through, but this build strikes none, so the narration speaks to the counts.
import {start, lastBlock, clickOn, runCommand, frame} from '../../lib/ps.mjs';

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  await runCommand(page,
    'Get-ChildItem -Recurse -File | Where-Object Length -gt 60 | Sort-Object Length -Descending | Select-Object -First 3 Name, Length');
  const xray = lastBlock(page).locator('[data-testid="pipeline-xray"]');
  await xray.waitFor({state: 'visible', timeout: 15_000});
  await frame(lastBlock(page));
  await d.mark('strip');
  await d.sleep(2600);

  await vo;
  vo = d.say('n2', {wait: false});
  const stages = xray.locator('[data-testid="xray-stage"]');
  const detail = lastBlock(page).locator('[data-testid="xray-detail"]');
  for (const i of [0, 1, 3]) {
    if (i === 1) { await vo; vo = d.say('n3', {wait: false}); }
    await clickOn(page, stages.nth(i));
    await detail.waitFor({state: 'visible', timeout: 10_000});
    await d.mark(`stage${i}`);
    await d.sleep(2600);
  }

  await vo;
  vo = d.say('n4', {wait: false});
  // A second, PowerShell-native pipeline: custom objects through a filter.
  await runCommand(page,
    "1..12 | ForEach-Object { [pscustomobject]@{ Job = \"build-$_\"; Minutes = $_ * 3 } } | Where-Object Minutes -ge 24");
  const x2 = lastBlock(page).locator('[data-testid="pipeline-xray"]');
  await x2.waitFor({state: 'visible', timeout: 15_000});
  await frame(lastBlock(page));
  await clickOn(page, x2.locator('[data-testid="xray-stage"]').nth(1));
  await d.mark('custom');
  await d.sleep(2500);
  await vo;
  await d.sleep(1000);
};
