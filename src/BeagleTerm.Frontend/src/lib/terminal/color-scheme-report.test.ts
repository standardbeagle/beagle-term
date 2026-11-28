import { describe, it, expect } from 'vitest';
import {
  colorSchemeReport,
  colorSchemeModeReport,
  registerColorSchemeReporting,
  type Appearance,
  type ColorSchemeTerminal
} from './color-scheme-report';

type Params = (number | number[])[];

function fake() {
  const csi = new Map<string, (p: Params) => boolean>();
  const esc = new Map<string, () => boolean>();
  const inputs: Array<{ data: string; user?: boolean }> = [];
  const term: ColorSchemeTerminal = {
    parser: {
      registerCsiHandler(id, h) {
        const key = `${id.prefix ?? ''}${id.intermediates ?? ''}${id.final}`;
        csi.set(key, h);
        return { dispose: () => csi.delete(key) };
      },
      registerEscHandler(id, h) {
        esc.set(id.final, h);
        return { dispose: () => esc.delete(id.final) };
      }
    },
    input(data, user) { inputs.push({ data, user }); }
  };
  let appearance: Appearance = 'dark';
  const listeners = new Set<() => void>();
  const source = {
    current: () => appearance,
    onChange(fn: () => void) { listeners.add(fn); return () => listeners.delete(fn); }
  };
  const setTheme = (a: Appearance) => { appearance = a; for (const l of listeners) l(); };
  return { term, source, csi, esc, inputs, setTheme, listeners };
}

describe('colour-scheme reports', () => {
  it('numbers dark 1 and light 2', () => {
    expect(colorSchemeReport('dark')).toBe('\x1b[?997;1n');
    expect(colorSchemeReport('light')).toBe('\x1b[?997;2n');
    expect(colorSchemeModeReport(true)).toBe('\x1b[?2031;1$y');
    expect(colorSchemeModeReport(false)).toBe('\x1b[?2031;2$y');
  });

  it('answers CSI ? 996 n from the theme, as output not typing', () => {
    const f = fake();
    registerColorSchemeReporting(f.term, f.source);
    expect(f.csi.get('?n')!([996])).toBe(true);
    f.setTheme('light');
    expect(f.csi.get('?n')!([996])).toBe(true);
    expect(f.inputs).toEqual([
      { data: '\x1b[?997;1n', user: false },
      { data: '\x1b[?997;2n', user: false }
    ]);
  });

  it('leaves every other private DSR to xterm', () => {
    const f = fake();
    registerColorSchemeReporting(f.term, f.source);
    expect(f.csi.get('?n')!([6])).toBe(false);
    expect(f.inputs).toEqual([]);
  });

  it('sends nothing on a theme change until the program subscribes', () => {
    const f = fake();
    const r = registerColorSchemeReporting(f.term, f.source);
    f.setTheme('light');
    expect(f.inputs).toEqual([]);
    expect(r.subscribed).toBe(false);
  });

  it('pushes the report on every theme change while 2031 is set, and stops on reset', () => {
    const f = fake();
    const r = registerColorSchemeReporting(f.term, f.source);
    // Never claimed, so xterm still applies the other modes of the same sequence.
    expect(f.csi.get('?h')!([1000, 2031])).toBe(false);
    expect(r.subscribed).toBe(true);
    f.setTheme('light');
    f.setTheme('dark');
    expect(f.inputs.map((i) => i.data)).toEqual(['\x1b[?997;2n', '\x1b[?997;1n']);
    expect(f.csi.get('?l')!([2031])).toBe(false);
    f.setTheme('light');
    expect(f.inputs).toHaveLength(2);
  });

  it('finds 2031 anywhere in the list, sub-param form included; other modes leave it alone', () => {
    const f = fake();
    const r = registerColorSchemeReporting(f.term, f.source);
    f.csi.get('?h')!([1049, [2031, 1]]);
    expect(r.subscribed).toBe(true); // a sub-param form still names 2031
    f.csi.get('?l')!([2031]);
    f.csi.get('?h')!([25]);
    expect(r.subscribed).toBe(false);
  });

  it('answers DECRQM for 2031 with its state, and nothing else', () => {
    const f = fake();
    registerColorSchemeReporting(f.term, f.source);
    expect(f.csi.get('?$p')!([2031])).toBe(true);
    f.csi.get('?h')!([2031]);
    expect(f.csi.get('?$p')!([2031])).toBe(true);
    expect(f.csi.get('?$p')!([1000])).toBe(false);
    expect(f.inputs.map((i) => i.data)).toEqual(['\x1b[?2031;2$y', '\x1b[?2031;1$y']);
  });

  it('RIS unsubscribes without claiming the reset', () => {
    const f = fake();
    const r = registerColorSchemeReporting(f.term, f.source);
    f.csi.get('?h')!([2031]);
    expect(f.esc.get('c')!()).toBe(false);
    expect(r.subscribed).toBe(false);
  });

  it('dispose drops the theme subscription and the handlers', () => {
    const f = fake();
    const r = registerColorSchemeReporting(f.term, f.source);
    r.dispose();
    expect(f.listeners.size).toBe(0);
    expect(f.csi.size).toBe(0);
    expect(f.esc.size).toBe(0);
  });
});
