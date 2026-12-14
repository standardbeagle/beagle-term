import { beforeEach, describe, expect, it } from 'vitest';
import { hostNames } from '$lib/stores/host-names.svelte';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { hostComputerOf, hostLabelOf, hostTitleOf, parseSshKey } from './host-name';

/** The hub as the user's UI showed it: one machine, reached at its tailnet address. */
const HUB = 'beagle@100.64.0.12:22';

beforeEach(() => {
  hostNames.reset();
  hostIdentity.reset();
});

/** The hub reached by DNS names (a tailnet name and a LAN name): names, so the computer's name may lead. */
const HUB_TS = 'beagle@hub.tailnet.ts.net:22';
const HUB_LAN = 'beagle@hub.lan:22';

describe('hostLabelOf — the computer, not the address', () => {
  it('names a host reached at an ADDRESS that nothing names by the address, the computer only in the tooltip', () => {
    // A connection typed by hand at an address: the computer's own name (`uname -n`) is not a name the user gave it.
    expect(hostLabelOf(HUB, '100.64.0.12')).toBe('100.64.0.12');
    hostIdentity.learn(HUB, 'basehub');
    expect(hostLabelOf(HUB, '100.64.0.12')).toBe('100.64.0.12');
    expect(hostTitleOf(HUB)).toBe('100.64.0.12 (basehub) · beagle@100.64.0.12:22');
  });

  it('names a host reached by a DNS name by the computer the backend reported, the key in the tooltip', () => {
    hostIdentity.learn(HUB_TS, 'basehub');
    expect(hostLabelOf(HUB_TS)).toBe('basehub');
    expect(hostTitleOf(HUB_TS)).toBe('basehub · beagle@hub.tailnet.ts.net:22');
  });

  it('tells two names of one computer apart by host', () => {
    hostIdentity.learn(HUB_TS, 'basehub');
    hostIdentity.learn(HUB_LAN, 'basehub');
    expect(hostLabelOf(HUB_TS)).toBe('basehub (hub.tailnet.ts.net)');
    expect(hostLabelOf(HUB_LAN)).toBe('basehub (hub.lan)');
    // A list of computers names it once.
    expect(hostComputerOf(HUB_TS)).toBe('basehub');
    expect(hostComputerOf(HUB_LAN)).toBe('basehub');
  });

  it('matches names whatever their case', () => {
    hostIdentity.learn(HUB_TS, 'basehub');
    hostIdentity.learn('beagle@basehub.local:22', 'Basehub');
    expect(hostLabelOf(HUB_TS)).toBe('basehub (hub.tailnet.ts.net)');
  });

  it('names a computer by the alias the user reaches it by, on every key it is known under', () => {
    // docs/design/terminal-names.md, Decision 3: one machine, one label — the user's alias, never the alias on one
    // card and the computer's own name on the next. The computer's name is the tooltip's.
    hostIdentity.learn('beagle@buildhost2:22', 'devbox-7f3a');
    hostIdentity.learn(HUB.replace('100.64.0.12', '100.64.0.99'), 'devbox-7f3a');
    hostIdentity.learn('local', 'devbox-7f3a');
    expect(hostLabelOf('beagle@buildhost2:22')).toBe('buildhost2');
    expect(hostLabelOf('beagle@100.64.0.99:22')).toBe('buildhost2');
    expect(hostLabelOf('local')).toBe('buildhost2');
    expect(hostComputerOf('local')).toBe('buildhost2');
    expect(hostTitleOf('beagle@buildhost2:22')).toBe('buildhost2 (devbox-7f3a) · beagle@buildhost2:22');
    expect(hostTitleOf('local')).toBe('buildhost2 (devbox-7f3a)');
  });

  it('keeps an alias that is the computer name as it was, and a rename above all', () => {
    hostIdentity.learn('beagle@buildhost2:22', 'devbox-7f3a');
    hostNames.rename('beagle@buildhost2:22', 'Build box');
    expect(hostLabelOf('beagle@buildhost2:22')).toBe('Build box');
  });

  it('never takes a dotted name or an address for an alias', () => {
    hostIdentity.learn(HUB_TS, 'basehub');
    hostIdentity.learn(HUB, 'basehub');
    expect(hostLabelOf(HUB)).toBe('100.64.0.12');
    expect(hostLabelOf(HUB_TS)).toBe('basehub (hub.tailnet.ts.net)');
  });

  it('puts the user in front only when two users share one host', () => {
    hostIdentity.learn('beagle@buildhost3:22', 'buildhost3');
    hostIdentity.learn('root@buildhost3:22', 'buildhost3');
    expect(hostLabelOf('beagle@buildhost3:22')).toBe('beagle@buildhost3');
    expect(hostLabelOf('root@buildhost3:22')).toBe('root@buildhost3');
  });

  it('names the port when only the port differs', () => {
    hostIdentity.learn('beagle@buildhost3:22', 'buildhost3');
    hostIdentity.learn('beagle@buildhost3:2222', 'buildhost3');
    expect(hostLabelOf('beagle@buildhost3:2222')).toBe('buildhost3 (:2222)');
  });

  it("leaves a renamed connection out of its twins' comparison, and prints the rename", () => {
    hostIdentity.learn(HUB_TS, 'basehub');
    hostIdentity.learn(HUB_LAN, 'basehub');
    hostNames.rename(HUB_LAN, 'hub (LAN)');
    expect(hostLabelOf(HUB_LAN)).toBe('hub (LAN)');
    expect(hostLabelOf(HUB_TS)).toBe('basehub');
  });

  it('pairs a WSL distro with the Windows computer it runs on', () => {
    hostIdentity.learn('local', 'basebox');
    hostIdentity.learn('Ubuntu-24.04', 'basebox (WSL Ubuntu-24.04)');
    hostIdentity.learn('default', 'basebox (WSL)');
    expect(hostLabelOf('local')).toBe('basebox');
    expect(hostLabelOf('Ubuntu-24.04', 'Ubuntu-24.04')).toBe('basebox (WSL Ubuntu-24.04)');
    expect(hostLabelOf('default')).toBe('basebox (WSL)');
    // The name already says the distro; the tooltip does not repeat it.
    expect(hostTitleOf('Ubuntu-24.04')).toBe('basebox (WSL Ubuntu-24.04)');
  });

  it('names this computer, and treats no key as this computer', () => {
    expect(hostLabelOf('local')).toBe('This PC');
    expect(hostLabelOf(null)).toBe('This PC');
    hostIdentity.learn('local', 'basebox');
    expect(hostLabelOf(undefined)).toBe('basebox');
    expect(hostTitleOf('local')).toBe('basebox');
  });

  it('falls back to the alias, then the label, then the address when no name is known', () => {
    expect(hostLabelOf('testuser@beagle-test-ssh:2232', '127.0.0.1')).toBe('beagle-test-ssh');
    expect(hostLabelOf(HUB, 'hub.tailnet.ts.net')).toBe('hub.tailnet.ts.net');
    expect(hostLabelOf(HUB)).toBe('100.64.0.12');
    expect(hostLabelOf('Ubuntu-24.04')).toBe('Ubuntu-24.04');
    expect(hostLabelOf('default')).toBe('WSL');
  });
});

describe('parseSshKey', () => {
  it('reads user, host and port of an SSH key and nothing else', () => {
    expect(parseSshKey('beagle@100.64.0.12:22')).toEqual({ user: 'beagle', host: '100.64.0.12', port: '22' });
    expect(parseSshKey('local')).toBeNull();
    expect(parseSshKey('Ubuntu-24.04')).toBeNull();
    expect(parseSshKey('psremote:ssh:u@h:22')).toBeNull();
  });
});

describe('hostLabelOf — a host that is down keeps the name the user knows it by', () => {
  it("uses the label the backend last gave the key when this call has none", () => {
    // A connect at an address the SSH config names: the backend labels it by the alias.
    hostIdentity.learnLabel('dev@192.0.2.7:22', 'buildbox');
    hostIdentity.learn('dev@192.0.2.7:22', 'vendor-Laptop-1234');
    expect(hostLabelOf('dev@192.0.2.7:22')).toBe('buildbox');
    expect(hostTitleOf('dev@192.0.2.7:22')).toContain('vendor-Laptop-1234');
  });

  it("shows an address no alias names as the address, the computer's own name only in the tooltip", () => {
    hostIdentity.learn('dev@192.0.2.9:22', 'vendor-Laptop-1234');
    expect(hostLabelOf('dev@192.0.2.9:22')).toBe('192.0.2.9');
    expect(hostTitleOf('dev@192.0.2.9:22')).toBe('192.0.2.9 (vendor-Laptop-1234) · dev@192.0.2.9:22');
  });

  it('an address of a computer the user reaches by an alias elsewhere reads as that alias', () => {
    hostIdentity.learn('dev@buildbox:22', 'vendor-Laptop-1234');
    hostIdentity.learn('dev@192.0.2.9:22', 'vendor-Laptop-1234');
    expect(hostLabelOf('dev@192.0.2.9:22')).toBe('buildbox');
  });
});

