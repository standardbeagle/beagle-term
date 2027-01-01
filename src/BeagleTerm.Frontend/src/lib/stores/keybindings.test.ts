import { describe, it, expect } from 'vitest';
import { keybindingsStore, KEYMAP } from './keybindings.svelte';
import type { KeybindingAction, TreeAction } from './keybindings.svelte';

/**
 * Build a minimal KeyboardEvent-like object. The store only reads `key` and the
 * four modifier flags, so a plain object cast is sufficient (no jsdom needed).
 */
function kev(opts: {
  key: string;
  ctrl?: boolean;
  shift?: boolean;
  alt?: boolean;
  meta?: boolean;
}): KeyboardEvent {
  return {
    key: opts.key,
    ctrlKey: !!opts.ctrl,
    shiftKey: !!opts.shift,
    altKey: !!opts.alt,
    metaKey: !!opts.meta,
  } as unknown as KeyboardEvent;
}

describe('keybindings — alias resolution', () => {
  it('Space binding matches an event whose key is a literal space', () => {
    // Tree binding `Space` → tree:activate; KEY_ALIASES maps space → ' '.
    expect(keybindingsStore.matchTreeAction(kev({ key: ' ' }))).toBe('tree:activate');
  });

  it('Left binding matches an event whose key is ArrowLeft', () => {
    // Tree binding `Left` → tree:collapse; KEY_ALIASES maps left → 'arrowleft'.
    expect(keybindingsStore.matchTreeAction(kev({ key: 'ArrowLeft' }))).toBe('tree:collapse');
  });

  it('arrow + ctrl resolves the global desktop-navigation binding', () => {
    // Global `Ctrl+Left` → desktop:prev (distinct from the bare tree `Left`).
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowLeft', ctrl: true }))).toBe('desktop:prev');
  });
});

describe('keybindings — modifier handling', () => {
  it('matches a multi-modifier combo (Ctrl+Shift+Tab) regardless of source ordering', () => {
    // The signature builder emits modifiers in a fixed order (c,s,a,m) for BOTH the
    // config parse and the live event, so however a binding string lists its
    // modifiers, an event with the same flags set produces the identical signature.
    expect(keybindingsStore.processKeyEvent(kev({ key: 'Tab', ctrl: true, shift: true }))).toBe(
      'desktop:cycle-prev',
    );
    // Ctrl+Tab (one fewer modifier) is a different, distinct binding.
    expect(keybindingsStore.processKeyEvent(kev({ key: 'Tab', ctrl: true }))).toBe('desktop:cycle-next');
  });

  it('canonicalises key case: Shift+Alt+N matches an uppercase event key', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: 'N', shift: true, alt: true }))).toBe('process:new');
    // Same combo with a lowercase key (e.g. CapsLock semantics) is equivalent.
    expect(keybindingsStore.processKeyEvent(kev({ key: 'n', shift: true, alt: true }))).toBe('process:new');
  });

  it('a bare key binding matches both lowercase and uppercase (CapsLock) keys', () => {
    // Tree `I` → tree:info. canonicalKey lowercases, so 'i' and 'I' (no shift,
    // CapsLock) both canonicalise to ':i'.
    expect(keybindingsStore.matchTreeAction(kev({ key: 'i' }))).toBe('tree:info');
    expect(keybindingsStore.matchTreeAction(kev({ key: 'I' }))).toBe('tree:info');
  });

  it('does NOT strip shift: a Shift+key event differs from the bare binding', () => {
    // Shift IS part of the signature, so Shift+i (signature s:i) is not the bare i (:i).
    expect(keybindingsStore.matchTreeAction(kev({ key: 'i', shift: true }))).toBeNull();
  });

  it('an extra modifier prevents a match (Ctrl+Shift+T does not match Ctrl+T)', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: 'T', ctrl: true }))).toBe('desktop:new');
    expect(keybindingsStore.processKeyEvent(kev({ key: 'T', ctrl: true, shift: true }))).toBeNull();
  });
});

describe('keybindings — generated desktop-switch bindings', () => {
  it('Ctrl+1..Ctrl+9 each resolve to the zero-based desktop:switch-N action', () => {
    for (let n = 1; n <= 9; n++) {
      const action = keybindingsStore.processKeyEvent(kev({ key: String(n), ctrl: true }));
      expect(action).toBe(`desktop:switch-${n - 1}` as KeybindingAction);
    }
  });

  it('Ctrl+0 is not bound (range is 1..9)', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: '0', ctrl: true }))).toBeNull();
  });
});

describe('keybindings — context separation', () => {
  it('a tree-context binding is matched by matchTreeAction but NOT by processKeyEvent', () => {
    const treeEvent = kev({ key: 'i' });
    expect(keybindingsStore.matchTreeAction(treeEvent)).toBe('tree:info');
    expect(keybindingsStore.processKeyEvent(treeEvent)).toBeNull();
  });

  it('a global binding is matched by processKeyEvent but NOT by matchTreeAction', () => {
    const globalEvent = kev({ key: 'T', ctrl: true });
    expect(keybindingsStore.processKeyEvent(globalEvent)).toBe('desktop:new');
    expect(keybindingsStore.matchTreeAction(globalEvent)).toBeNull();
  });

  it('Enter activates a tree item but is inert globally', () => {
    expect(keybindingsStore.matchTreeAction(kev({ key: 'Enter' }))).toBe('tree:activate');
    expect(keybindingsStore.processKeyEvent(kev({ key: 'Enter' }))).toBeNull();
  });
});

describe('keybindings — the command line', () => {
  it('Ctrl+Shift+Enter opens a new pane, apart from Ctrl+Enter, and the help lists it', () => {
    expect(keybindingsStore.matchCommandAction(kev({ key: 'Enter', ctrl: true, shift: true }))).toBe('command:new-pane');
    expect(keybindingsStore.matchCommandAction(kev({ key: 'Enter', ctrl: true }))).toBe('command:alternate');
    expect(keybindingsStore.matchCommandAction(kev({ key: 'Enter', shift: true }))).toBeNull();
    expect(keybindingsStore.getCommandBindings().some((b) => b.keys === 'Ctrl+Shift+Enter' && b.action === 'command:new-pane')).toBe(true);
  });
});

describe('keybindings — getKeysForAction', () => {
  it('returns the display combo for a known global action', () => {
    expect(keybindingsStore.getKeysForAction('command:focus')).toBe('Ctrl+/');
    expect(keybindingsStore.getKeysForAction('desktop:new')).toBe('Ctrl+T');
  });

  it('returns the display combo for a known tree action', () => {
    expect(keybindingsStore.getKeysForAction('tree:info')).toBe('I');
  });

  it('returns null for an action with no binding', () => {
    expect(keybindingsStore.getKeysForAction('does:not-exist' as TreeAction)).toBeNull();
  });
});

describe('keybindings — KEYMAP integrity', () => {
  it('every config binding maps to a unique signature within its context (no collisions)', () => {
    // A duplicate signature would mean one binding silently shadows another in the
    // compiled lookup map. Recompute signatures the same way the store does.
    const MODS: Record<string, string> = { ctrl: 'c', control: 'c', shift: 's', alt: 'a', option: 'a', meta: 'm', cmd: 'm', command: 'm', win: 'm', super: 'm' };
    const ALIASES: Record<string, string> = { left: 'arrowleft', right: 'arrowright', up: 'arrowup', down: 'arrowdown', esc: 'escape', space: ' ', spacebar: ' ' };
    const sig = (keys: string) => {
      const m = { c: false, s: false, a: false, mm: false };
      let key = '';
      for (const raw of keys.split('+')) {
        const t = raw.trim().toLowerCase();
        if (MODS[t]) {
          const f = MODS[t];
          if (f === 'c') m.c = true; else if (f === 's') m.s = true; else if (f === 'a') m.a = true; else m.mm = true;
        } else {
          key = ALIASES[t] ?? t;
        }
      }
      return `${m.c ? 'c' : ''}${m.s ? 's' : ''}${m.a ? 'a' : ''}${m.mm ? 'm' : ''}:${key}`;
    };

    for (const context of ['global', 'tree', 'rail', 'git', 'command'] as const) {
      const seen = new Map<string, string>();
      for (const b of KEYMAP[context]) {
        const s = sig(b.keys);
        // tree:activate is intentionally bound to both Enter and Space — different
        // signatures, same action, which is fine. We only guard signature collisions.
        expect(seen.has(s), `duplicate signature ${s} in ${context} (${b.keys} vs ${seen.get(s)})`).toBe(false);
        seen.set(s, b.keys);
      }
    }
  });
});

describe('keybindings — the rail context (spec §5.1)', () => {
  it('maps the tree keys and the destructive keys to rail actions', () => {
    expect(keybindingsStore.matchRailAction(kev({ key: 'ArrowDown' }))).toBe('rail:next');
    expect(keybindingsStore.matchRailAction(kev({ key: 'Enter' }))).toBe('rail:open');
    expect(keybindingsStore.matchRailAction(kev({ key: 'Enter', ctrl: true }))).toBe('rail:open-stay');
    expect(keybindingsStore.matchRailAction(kev({ key: 'w', ctrl: true }))).toBe('rail:close');
    expect(keybindingsStore.matchRailAction(kev({ key: 'Delete' }))).toBe('rail:close');
    expect(keybindingsStore.matchRailAction(kev({ key: 'ArrowUp', ctrl: true, shift: true }))).toBe('rail:move-up');
  });

  it('maps `/` to the filter on any layout, and Ctrl+/ stays the global command focus', () => {
    expect(keybindingsStore.matchRailAction(kev({ key: '/' }))).toBe('rail:filter');
    // German layout: `/` is Shift+7; the character decides, not the chord.
    expect(keybindingsStore.matchRailAction(kev({ key: '/', shift: true }))).toBe('rail:filter');
    expect(keybindingsStore.matchRailAction(kev({ key: '/', ctrl: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: '/', ctrl: true }))).toBe('command:focus');
    // Settings answers the convention every editor and browser shares, and the help lists it.
    expect(keybindingsStore.processKeyEvent(kev({ key: ',', ctrl: true }))).toBe('app:settings');
    expect(keybindingsStore.getKeysForAction('app:settings')).toBe('Ctrl+,');
    expect(keybindingsStore.getRailBindings().some((b) => b.keys === '/' && b.action === 'rail:filter')).toBe(true);
  });

  it('swallows Ctrl+arrows so they never switch desktops from inside the rail', () => {
    for (const key of ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown']) {
      expect(keybindingsStore.matchRailAction(kev({ key, ctrl: true }))).toBe('rail:consume');
    }
  });

  it('leaves the global keys that stay global while the rail has focus', () => {
    for (const e of [kev({ key: 'Tab', ctrl: true }), kev({ key: '1', ctrl: true }), kev({ key: 't', ctrl: true }), kev({ key: 'b', ctrl: true })]) {
      expect(keybindingsStore.matchRailAction(e)).toBeNull();
    }
  });

  it('binds Ctrl+Shift+B globally; Ctrl+B belongs to the program, not a global binding', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: 'B', ctrl: true, shift: true }))).toBe('rail:focus-toggle');
    expect(keybindingsStore.processKeyEvent(kev({ key: 'b', ctrl: true }))).toBeNull();
  });

  it('lists no swallowed key in the help overlay', () => {
    expect(keybindingsStore.getRailBindings().some((b) => b.action === 'rail:consume')).toBe(false);
  });
});

describe('keybindings — the git panel context', () => {
  const withTarget = (key: string, target: unknown, extra: Record<string, unknown> = {}) =>
    ({ ...kev({ key }), target, repeat: false, ...extra }) as unknown as KeyboardEvent;

  it('maps the bare keys on the panel itself', () => {
    expect(keybindingsStore.matchGitAction(withTarget('r', { tagName: 'DIV' }))).toBe('git:refresh');
    expect(keybindingsStore.matchGitAction(withTarget('4', { tagName: 'BUTTON' }))).toBe('git:tab-stash');
    expect(keybindingsStore.matchGitAction(withTarget('p', { tagName: 'DIV' }))).toBe('git:push');
  });

  it('never acts while typing in a field of the panel', () => {
    expect(keybindingsStore.matchGitAction(withTarget('p', { tagName: 'TEXTAREA' }))).toBeNull();
    expect(keybindingsStore.matchGitAction(withTarget('a', { tagName: 'INPUT', type: 'text' }))).toBeNull();
    expect(keybindingsStore.matchGitAction(withTarget('a', { tagName: 'DIV', isContentEditable: true }))).toBeNull();
    // A checkbox is not a text field: the keys still work from it.
    expect(keybindingsStore.matchGitAction(withTarget('a', { tagName: 'INPUT', type: 'checkbox' }))).toBe('git:stage-all');
  });

  it('ignores modified and auto-repeated keys', () => {
    expect(keybindingsStore.matchGitAction(withTarget('p', { tagName: 'DIV' }, { ctrlKey: true }))).toBeNull();
    expect(keybindingsStore.matchGitAction(withTarget('p', { tagName: 'DIV' }, { repeat: true }))).toBeNull();
  });

  it('is listed for the help overlay', () => {
    expect(keybindingsStore.getGitBindings().length).toBeGreaterThan(10);
  });
});

/**
 * The dock from the keyboard. Ctrl+Shift+D sends the front process to the dock and Ctrl+Shift+F
 * goes into it; inside, the `dock` context walks the cards. These replaced four Shift+Alt bindings
 * of an older "background" vocabulary — two of which (cycle left/right) were never dispatched.
 */
describe('keybindings — the dock', () => {
  it('Ctrl+Shift+D sends to the dock, Ctrl+Shift+F goes into it', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: 'D', ctrl: true, shift: true }))).toBe('dock:send');
    expect(keybindingsStore.processKeyEvent(kev({ key: 'F', ctrl: true, shift: true }))).toBe('dock:focus');
  });

  it('leaves the keys terminal programs use alone: Ctrl+D/E/F, Alt+Enter, every Alt+arrow', () => {
    expect(keybindingsStore.processKeyEvent(kev({ key: 'd', ctrl: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'e', ctrl: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'f', ctrl: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'Enter', alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowRight', alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowDown', alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowDown', shift: true, alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowUp', shift: true, alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowLeft', shift: true, alt: true }))).toBeNull();
    expect(keybindingsStore.processKeyEvent(kev({ key: 'ArrowRight', shift: true, alt: true }))).toBeNull();
  });

  it('binds each key once: neither dock key collides with another global binding', () => {
    const keys = KEYMAP.global.map((b) => b.keys.toLowerCase());
    expect(keys.filter((k) => k === 'ctrl+shift+d')).toHaveLength(1);
    expect(keys.filter((k) => k === 'ctrl+shift+f')).toHaveLength(1);
  });

  it('has no binding left over from the background vocabulary', () => {
    const actions = KEYMAP.global.map((b) => b.action as string);
    for (const gone of ['process:foreground-next', 'process:background', 'process:cycle-prev', 'process:cycle-next']) {
      expect(actions).not.toContain(gone);
    }
    expect(KEYMAP.global.find((b) => b.action === 'dock:send')?.description).toMatch(/^Send to dock/);
  });

  it.each([
    ['ArrowDown', 'dock:next'],
    ['ArrowRight', 'dock:next'],
    ['ArrowUp', 'dock:prev'],
    ['ArrowLeft', 'dock:prev'],
    ['Home', 'dock:first'],
    ['End', 'dock:last'],
    ['Enter', 'dock:undock'],
    [' ', 'dock:undock'],
    ['Delete', 'dock:shutdown'],
    ['Escape', 'dock:leave'],
  ])('maps %s on a focused card to %s', (key, action) => {
    expect(keybindingsStore.matchDockAction(kev({ key }))).toBe(action);
  });

  it('leaves Alt+Up/Down to the list\'s own reorder', () => {
    expect(keybindingsStore.matchDockAction(kev({ key: 'ArrowUp', alt: true }))).toBeNull();
    expect(keybindingsStore.matchDockAction(kev({ key: 'ArrowDown', alt: true }))).toBeNull();
  });

  it('is listed for the help overlay', () => {
    expect(keybindingsStore.getDockBindings().map((b) => b.action)).toContain('dock:undock');
    expect(keybindingsStore.getBindingsByTier(1).map((b) => b.keys)).toEqual(
      expect.arrayContaining(['Ctrl+Shift+D', 'Ctrl+Shift+F']),
    );
  });
});
