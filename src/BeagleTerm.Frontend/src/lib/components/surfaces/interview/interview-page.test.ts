// @vitest-environment jsdom
// The page bctl draws where there is no window (tools/bctl/interview.html), the third drawing of a round: its own script is run
// here, and driven by its own controls. The window and the phone share InterviewSurface.svelte.
import { readFileSync } from 'node:fs';
import { beforeEach, describe, expect, it } from 'vitest';

const html = readFileSync('../../tools/bctl/interview.html', 'utf8');
const script = html.slice(html.lastIndexOf('<script>') + '<script>'.length, html.lastIndexOf('</script>'));

type Sent = { action: string; answers: Record<string, Record<string, unknown>> };
let sent: Sent[] = [];
let show: (data: unknown) => void;

beforeEach(() => {
  sent = [];
  document.body.innerHTML = '<div class="app" id="app"></div>';
  const beagle = {
    action: (action: string, values: { answers: Sent['answers'] }) => { sent.push({ action, answers: values.answers }); },
    onData: (h: (data: unknown) => void) => { show = h; }
  };
  Object.assign(window, { beagle });
  new Function(script)();
});

const ask = (...questions: unknown[]) => show({ app: 'beagle-interview/1', round: 1, status: 'asking', questions });
const press = (text: string) => {
  const b = [...document.querySelectorAll<HTMLButtonElement>('button')].find((x) => x.textContent?.includes(text));
  if (!b) throw new Error(`no button "${text}"`);
  expect(b.disabled).toBe(false);
  b.dispatchEvent(new Event('pointerdown', { bubbles: true }));
  b.click();
};
const store = { id: 'store', title: 'Store?', kind: 'choice', options: [{ id: 'a', label: 'SQLite' }, { id: 'b', label: 'JSONL' }] };
const more = { id: 'more', title: 'Anything else?', kind: 'text', required: false };

describe('the page\'s optional questions', () => {
  it('marks one Optional, draws the last text field without a card, and sends the round without it', () => {
    ask(store, more);
    expect(document.querySelectorAll('.q')).toHaveLength(1);
    expect(document.body.textContent).toContain('Anything else? Optional');
    expect(document.body.textContent).not.toContain('in your own words');
    press('SQLite');
    press('Send answers');
    expect(sent).toEqual([{ action: 'answer', answers: {
      store: { choice: 'a', seconds: expect.any(Number) }, more: { leftEmpty: true, seconds: 0 }
    } }]);
  });

  it('sends what was begun on one', () => {
    ask(store, {
      id: 'chart', title: 'Right?', kind: 'chart', required: false,
      chart: { type: 'bar', categories: ['Mon', 'Tue'], series: [{ id: 's', label: 'Sales', values: [1, 2] }] }
    });
    press('Add');
    press('SQLite');
    press('Send answers');
    expect(sent[0].answers.chart).toMatchObject({ annotations: [{ series: 's', from: 0, tag: 'wrong' }] });
    expect(sent[0].answers.chart).not.toHaveProperty('leftEmpty');
  });

  it('a required one still has to be answered', () => {
    ask(store, more);
    expect([...document.querySelectorAll('button')].find((b) => b.textContent === 'Send answers')?.disabled).toBe(true);
  });
});
