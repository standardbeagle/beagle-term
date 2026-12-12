import { describe, it, expect } from 'vitest';

/**
 * Components print a host through the one host-name rule, never a raw host field.
 *
 * The same machine read `100.64.0.12` in a command block, `beagle@100.64.0.12` in the status
 * bar, `workspace://beagle@100.64.0.12:22` in a tab's tooltip and `basehub` in the fleet
 * panel, because each component printed whatever address or URI it had to hand. Every host is now
 * printed by `hostLabelOf` (tooltip: `hostTitleOf`; one per computer: `hostComputerOf`;
 * `getHostname(sessionManagerId)` wraps it), which names the COMPUTER (`host-name.ts`).
 *
 * This scans every component's markup — text, and the `title` / `aria-label` / `label` /
 * `placeholder` attributes a person reads — for an expression that reads a host-ish field
 * (`.host`, `.hostLabel`, `.hostname`, `.hostKey`, `.connectionKey`, `.connectionUri`, `.uri`,
 * `host.label`, `host.key`) without passing through one of those helpers, and every component for
 * `uriHost(` (a URI is not a name). A value already produced by the rule under a host-ish name, or
 * a field that is configuration rather than a host being named, goes in {@link ALLOWED} with why.
 * A plugin component that prints the machine names of its own registry (not connection addresses)
 * says so with a `host-display: names its own machines` comment and is not scanned.
 */

const sources = import.meta.glob<string>('/src/**/*.svelte', { query: '?raw', import: 'default', eager: true });

const HELPER = /\b(hostLabelOf|hostTitleOf|hostComputerOf|getHostname)\s*\(/;
const FIELD = /(\.\s*(host|hostLabel|hostname|hostName|hostKey|connectionKey|connectionUri|uri)\b(?!\s*\()|\bhost\.(label|key)\b)/;
const OWN_MACHINES = 'host-display: names its own machines';
const READ_ATTRS = new Set(['title', 'aria-label', 'label', 'placeholder', 'alt']);

/**
 * `<file>::<expression, whitespace collapsed>` → why it is not a host printed raw. Entries are
 * debt or deliberate; one that no longer matches fails {@link it} below, so the list only shrinks.
 */
const ALLOWED: Record<string, string> = {
  'lib/components/ConfirmReplaceServerDialog.svelte::p.connectionKey || \'unknown connection\'':
    'deliberate: the key verbatim beside the computer name, so two daemons on one machine are told apart',
  'lib/components/ConfirmReplaceServerDialog.svelte::attachedLine(p.connectionKey)':
    'not a host: the desktops attached to that key',
  'lib/components/ConnectionAutocomplete.svelte::item.uri':
    'configuration: the URI the picker is about to connect to, shown beside its name',
  'lib/components/ConnectionPicker.svelte::profile.hostname':
    'configuration: the address a saved profile is set up with',
  'lib/components/GotoOverlay.svelte::e.host ? ` · ${e.host}` : \'\'':
    'already the rule: goto entries take `host` from getHostname (goto-lookups.ts)',
  'lib/components/GotoOverlay.svelte::project.hostLabel ? ` · ${project.hostLabel}` : \'\'':
    'already the rule: resolveCodeProject is handed getHostname (code-project.ts)',
  'lib/components/SecretConsentDialog.svelte::hostOf(q.connectionKey)':
    'already the rule: hostOf is hostLabelOf with the user kept, which matters for a secret',
  'lib/components/rail/NodeRow.svelte::node.hostLabel':
    'already the rule: rail-nodes computes hostLabel with hostLabelOf',
  'lib/components/rail/NodeRow.svelte::`on ${node.hostLabel}`':
    'already the rule: rail-nodes computes hostLabel with hostLabelOf',
  'lib/components/rail/DesktopRow.svelte::host.label':
    'already the rule: DesktopTree.connectionInfo builds it with hostLabelOf',
  'lib/components/rail/InboxLens.svelte::entry.card.host':
    'already the rule: inbox-items cardOf builds it with hostLabelOf, and hostWorthShowing decides whether it shows',
  'mobile/components/CardHeader.svelte::identity.host':
    'already the rule: card-facts builds the chip with hostLabelOf, and hostWorthShowing decides whether it shows',
};

/** Markup only: scripts, styles and comments removed. */
function markupOf(src: string): string {
  return src
    .replace(/<script[\s\S]*?<\/script>/g, '')
    .replace(/<style[\s\S]*?<\/style>/g, '')
    .replace(/<!--[\s\S]*?-->/g, '');
}

/** Each `{…}` in the markup, with the attribute it is the value of (null for text). */
function expressions(markup: string): Array<{ attr: string | null; expr: string }> {
  const out: Array<{ attr: string | null; expr: string }> = [];
  for (let i = 0; i < markup.length; i++) {
    if (markup[i] !== '{') continue;
    let depth = 0;
    let j = i;
    for (; j < markup.length; j++) {
      if (markup[j] === '{') depth++;
      else if (markup[j] === '}' && --depth === 0) break;
    }
    const before = markup.slice(Math.max(0, i - 60), i);
    const attr = before.match(/([\w:-]+)=\s*["']?[^"'{}<>]*$/)?.[1] ?? null;
    out.push({ attr, expr: markup.slice(i + 1, j) });
    i = j;
  }
  return out;
}

/** What a person reads: text, and attributes they read. Block tags and `@const` print nothing. */
function isPrinted(attr: string | null, expr: string): boolean {
  const t = expr.trim();
  if (/^[#/:@]/.test(t)) return false;
  return attr === null || READ_ATTRS.has(attr);
}

function violations(): Array<{ key: string; file: string }> {
  const found: Array<{ key: string; file: string }> = [];
  for (const [path, src] of Object.entries(sources)) {
    const file = path.replace(/^\/src\//, '');
    if (file === 'lib/components/rail/HostTag.svelte') continue; // renders the label it is given
    if (src.includes(OWN_MACHINES)) continue;
    if (src.includes('uriHost(')) found.push({ key: `${file}::uriHost(`, file });
    for (const { attr, expr } of expressions(markupOf(src))) {
      if (!isPrinted(attr, expr)) continue;
      if (!FIELD.test(expr) || HELPER.test(expr)) continue;
      found.push({ key: `${file}::${expr.replace(/\s+/g, ' ').trim()}`, file });
    }
  }
  return found;
}

describe('host display invariant', () => {
  it('scans the components', () => {
    expect(Object.keys(sources).length).toBeGreaterThan(100);
  });

  it('no component prints a raw host, connection key or URI', () => {
    const fresh = violations().filter((v) => !(v.key in ALLOWED)).map((v) => v.key);
    expect(fresh, 'print the host through hostLabelOf / hostTitleOf (lib/utils/host-name.ts), or add the key to ALLOWED with why').toEqual([]);
  });

  it('every allowlist entry still matches something', () => {
    const current = new Set(violations().map((v) => v.key));
    expect(Object.keys(ALLOWED).filter((k) => !current.has(k))).toEqual([]);
  });

  it('detects the patterns it exists for', () => {
    const fake = '<script>let x;</script><span title={`on ${sm.hostLabel}`}>{proc.connectionUri}</span>{hostLabelOf(p.hostKey)}';
    const printed = expressions(markupOf(fake)).filter(({ attr, expr }) => isPrinted(attr, expr) && FIELD.test(expr) && !HELPER.test(expr));
    expect(printed.map((p) => p.expr)).toEqual(['`on ${sm.hostLabel}`', 'proc.connectionUri']);
  });
});
