import { describe, it, expect, beforeEach } from 'vitest';
import { hostLabelOf, hostTitleOf } from './host-name';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { hostAliases } from '$lib/stores/host-aliases.svelte';
import { hostNames } from '$lib/stores/host-names.svelte';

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
 *
 * The scan alone let the Desktops rail print a system name (`uname -n`) on every row: each chip already went through
 * `hostLabelOf`, so every expression it saw was clean. Two things were wrong that no markup expression shows — the
 * rule had no alias for a host connected at an address (so it fell through to the computer's own name), and whether
 * a row carries a chip at all was decided in a producer (`rail-nodes`: every row of a desktop that spanned two keys).
 * So an "already the rule" entry is no longer taken on its word: {@link PRODUCERS} names the file that builds each
 * allowlisted value, and that file must use the rule AND the decision of whether the chip shows. The behaviour
 * itself (alias over system name, a chip only off the group's host) is pinned at the bottom.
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
  'lib/components/ConnectionPicker.svelte::h.uri':
    'configuration: the URI a suggested host (ssh config, known_hosts, WSL) connects with, in its tooltip',
  'lib/components/GotoOverlay.svelte::project.hostLabel ? ` · ${project.hostLabel}` : \'\'':
    'already the rule: resolveCodeProject is handed getHostname (code-project.ts)',
  'lib/components/SecretConsentDialog.svelte::hostOf(q.connectionKey)':
    'already the rule: hostOf is hostLabelOf with the user kept, which matters for a secret',
  'lib/components/ProjectPicker.svelte::host.label':
    'already the rule: the caller names its hosts with hostLabelOf (AddWork)',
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
  'lib/components/plan/AllProjects.svelte::h.hostLabel':
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  'lib/components/plan/ProjectPage.svelte::h.hostLabel':
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  "lib/components/plan/PieceDetail.svelte::piece.old ? `, ${lastKnown(piece.hostLabel)}` : manyHosts ? `, ${onHost(piece.onHosts.map((h) => h.hostLabel))}` : ''":
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  'lib/components/plan/PieceDetail.svelte::t.old ? lastKnown(t.hostLabel) : `for ${spanText(now - t.startedAt)}`':
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  'lib/components/plan/GoalsView.svelte::hostInText(h.hostLabel)':
    "already the rule: project-goals.svelte.ts puts each host's label in with hostLabelOf",
  'lib/components/plan/NextDays.svelte::hostInText(h.hostLabel)':
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  'lib/components/plan/NextDays.svelte::hostInText(l.hostLabel)':
    "already the rule: project-plan.ts puts each host's label in with hostLabelOf",
  "lib/components/plan/WorkDetail.svelte::manyHosts ? ` on ${hostInText(row.hostLabel)}` : ''":
    "already the rule: the page makes a row's label with hostLabelOf",
};

/**
 * Every "already the rule" entry → the source that builds the value, and what that source must call: the host-name
 * rule, and the decision of whether a chip is worth showing at all (a name on every row of one host is noise).
 */
const PRODUCERS: Record<string, { file: string; uses: RegExp[] }> = {
  // Not chips: a line of text a person asked for (a goto result, a consent question) names its host every time.
  "lib/components/GotoOverlay.svelte::project.hostLabel ? ` · ${project.hostLabel}` : ''": { file: 'lib/utils/code-project.ts', uses: [/\bgetHostname\(/] },
  'lib/components/SecretConsentDialog.svelte::hostOf(q.connectionKey)': { file: 'lib/components/SecretConsentDialog.svelte', uses: [/\bhostLabelOf\(/] },
  'lib/components/ProjectPicker.svelte::host.label': { file: 'lib/components/plan/AddWork.svelte', uses: [/\bhostLabelOf\(/] },
  'lib/components/rail/NodeRow.svelte::node.hostLabel': { file: 'lib/utils/rail-nodes.ts', uses: [/\bhostLabelOf\(/, /\bsameComputer\(/] },
  'lib/components/rail/NodeRow.svelte::`on ${node.hostLabel}`': { file: 'lib/utils/rail-nodes.ts', uses: [/\bhostLabelOf\(/, /\bsameComputer\(/] },
  'lib/components/rail/DesktopRow.svelte::host.label': {
    file: 'lib/components/rail/DesktopTree.svelte',
    uses: [/\bhostLabelOf\(/, /\bhostTitleOf\(/, /\bquiet\b/, /\bisThisComputer\(/]
  },
  'lib/components/rail/InboxLens.svelte::entry.card.host': { file: 'lib/utils/inbox-items.ts', uses: [/\bhostLabelOf\(/, /\bhostWorthShowing\(/] },
  'mobile/components/CardHeader.svelte::identity.host': { file: 'mobile/card-facts.ts', uses: [/\bhostWorthShowing\(/] },
  'lib/components/plan/AllProjects.svelte::h.hostLabel': { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
  'lib/components/plan/ProjectPage.svelte::h.hostLabel': { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
  'lib/components/plan/GoalsView.svelte::hostInText(h.hostLabel)': { file: 'lib/stores/project-goals.svelte.ts', uses: [/\bhostLabelOf\(/] },
  'lib/components/plan/NextDays.svelte::hostInText(h.hostLabel)': { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
  'lib/components/plan/NextDays.svelte::hostInText(l.hostLabel)': { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
  "lib/components/plan/WorkDetail.svelte::manyHosts ? ` on ${hostInText(row.hostLabel)}` : ''": { file: 'lib/components/plan/NextDays.svelte', uses: [/\bhostLabelOf\(/] },
  "lib/components/plan/PieceDetail.svelte::piece.old ? `, ${lastKnown(piece.hostLabel)}` : manyHosts ? `, ${onHost(piece.onHosts.map((h) => h.hostLabel))}` : ''": { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
  'lib/components/plan/PieceDetail.svelte::t.old ? lastKnown(t.hostLabel) : `for ${spanText(now - t.startedAt)}`': { file: 'lib/utils/project-plan.ts', uses: [/\bhostLabelOf\(/] },
};

const producerSources = import.meta.glob<string>('/src/**/*.{ts,svelte}', { query: '?raw', import: 'default', eager: true });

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

  it('every "already the rule" entry names its producer, and the producer uses the rule and decides whether it shows', () => {
    const unproven = Object.entries(ALLOWED).filter(([k, why]) => why.startsWith('already the rule') && !PRODUCERS[k]).map(([k]) => k);
    expect(unproven, 'add the producer of this value to PRODUCERS').toEqual([]);
    const missing: string[] = [];
    for (const [key, { file, uses }] of Object.entries(PRODUCERS)) {
      const src = producerSources[`/src/${file}`];
      if (src === undefined) { missing.push(`${key}: ${file} not found`); continue; }
      for (const re of uses) if (!re.test(src)) missing.push(`${key}: ${file} does not use ${re.source}`);
    }
    expect(missing).toEqual([]);
  });

  it('detects the patterns it exists for', () => {
    const fake = '<script>let x;</script><span title={`on ${sm.hostLabel}`}>{proc.connectionUri}</span>{hostLabelOf(p.hostKey)}';
    const printed = expressions(markupOf(fake)).filter(({ attr, expr }) => isPrinted(attr, expr) && FIELD.test(expr) && !HELPER.test(expr));
    expect(printed.map((p) => p.expr)).toEqual(['`on ${sm.hostLabel}`', 'proc.connectionUri']);
  });
});

describe('a host is printed by its alias, never its system name, when an alias is known', () => {
  const profiles: Array<{ name: string; sshConfigHost?: string; connectionKey?: string }> = [];
  beforeEach(() => {
    hostIdentity.reset();
    hostNames.reset();
    hostAliases.reset();
    profiles.length = 0;
    hostAliases.source(() => profiles);
  });

  it('a connection made at an address takes its profile\'s alias; the system name goes to the tooltip', () => {
    hostIdentity.learn('dev@100.64.0.12:22', 'basehub');
    expect(hostLabelOf('dev@100.64.0.12:22', '100.64.0.12')).toBe('100.64.0.12');
    profiles.push({ name: 'buildhost2', connectionKey: 'dev@100.64.0.12:22' });
    expect(hostLabelOf('dev@100.64.0.12:22', '100.64.0.12')).toBe('buildhost2');
    expect(hostTitleOf('dev@100.64.0.12:22', '100.64.0.12')).toContain('(basehub)');
  });

  it('a profile\'s SSH-config host wins over its display name; a name with spaces is not an alias', () => {
    hostIdentity.learn('dev@100.64.0.13:22', 'basebox');
    profiles.push({ name: 'Build box (old)', connectionKey: 'dev@100.64.0.13:22' });
    expect(hostLabelOf('dev@100.64.0.13:22')).toBe('100.64.0.13');
    profiles[0].sshConfigHost = 'buildhost3';
    expect(hostLabelOf('dev@100.64.0.13:22')).toBe('buildhost3');
  });

  it('every key of the computer reads as the alias one of them has', () => {
    hostIdentity.learn('dev@100.64.0.12:22', 'basehub');
    hostIdentity.learn('dev@10.0.0.12:22', 'basehub');
    profiles.push({ name: 'buildhost2', connectionKey: 'dev@100.64.0.12:22' });
    expect(hostLabelOf('dev@10.0.0.12:22')).toBe('buildhost2');
  });
});
