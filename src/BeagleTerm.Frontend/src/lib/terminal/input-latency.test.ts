import { describe, it, expect, beforeEach, afterEach } from 'vitest';
import { createInputLatencyProbe, ECHO_MAX_AGE_MS, type InputLatencySummary } from './input-latency';
import { isUserTyping, noteUserInput, resetUserInput, TYPING_WINDOW_MS } from './input-activity';

describe('input latency probe', () => {
  let now: number;
  let reports: InputLatencySummary[];
  const make = () => createInputLatencyProbe(
    { now: () => now, report: (s) => reports.push(s) },
    { slowP95Ms: 100, reportEveryMs: 1000, minSamples: 4 }
  );

  beforeEach(() => {
    now = 0;
    reports = [];
  });

  function sample(probe: ReturnType<typeof make>, id: string, ms: number) {
    probe.inputSent(id);
    now += ms;
    probe.outputParsed(id);
  }

  it('scores only the first output after an input', () => {
    const probe = make();
    sample(probe, 'p', 30);
    now += 500;
    probe.outputParsed('p'); // a later chunk of the same echo, or unrelated output
    expect(probe.summary()?.count).toBe(1);
    expect(probe.summary()?.p50Ms).toBe(30);
  });

  it('keeps the first stamp while an echo is outstanding (key repeat)', () => {
    const probe = make();
    probe.inputSent('p');
    now += 40;
    probe.inputSent('p');
    now += 10;
    probe.outputParsed('p');
    expect(probe.summary()?.maxMs).toBe(50);
  });

  it('drops an input that got no echo in time', () => {
    const probe = make();
    probe.inputSent('p');
    now += ECHO_MAX_AGE_MS + 1;
    probe.outputParsed('p');
    expect(probe.summary()).toBeNull();
  });

  it('does not cross-attribute between terminals', () => {
    const probe = make();
    probe.inputSent('a');
    now += 20;
    probe.outputParsed('b');
    expect(probe.summary()).toBeNull();
  });

  it('reports only when slow, with enough samples, at most once per interval', () => {
    const probe = createInputLatencyProbe(
      { now: () => now, report: (s) => reports.push(s) },
      { slowP95Ms: 100, reportEveryMs: 60_000, minSamples: 4 }
    );
    for (let i = 0; i < 8; i++) sample(probe, 'p', 20);
    expect(reports).toEqual([]); // fast

    for (let i = 0; i < 8; i++) sample(probe, 'p', 400);
    expect(reports.length).toBe(1);
    expect(reports[0].p95Ms).toBe(400);

    for (let i = 0; i < 8; i++) sample(probe, 'p', 400);
    expect(reports.length).toBe(1); // still inside the interval
    now += 60_000;
    for (let i = 0; i < 4; i++) sample(probe, 'p', 400);
    expect(reports.length).toBe(2);
  });
});

describe('input activity', () => {
  afterEach(() => resetUserInput());

  it('counts as typing within the window after a key, and not after', () => {
    expect(isUserTyping(0)).toBe(false);
    noteUserInput(1000);
    expect(isUserTyping(1000 + TYPING_WINDOW_MS - 1)).toBe(true);
    expect(isUserTyping(1000 + TYPING_WINDOW_MS)).toBe(false);
  });
});
