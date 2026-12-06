import { beforeEach, describe, expect, it } from 'vitest';
import { hostNames } from '$lib/stores/host-names.svelte';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { hostComputerOf, hostLabelOf, hostTitleOf, parseSshKey } from './host-name';

/** The hub as the user's UI showed it: one machine, reached at its tailnet address. */
const HUB = 'beagle@100.69.135.95:22';

beforeEach(() => {
  hostNames.reset();
  hostIdentity.reset();
});

describe('hostLabelOf — the computer, not the address', () => {
  it('names a host by the computer the backend reported, not the address it was reached at', () => {
    expect(hostLabelOf(HUB, '100.69.135.95')).toBe('100.69.135.95');
    hostIdentity.learn(HUB, 'beagle-inspiron');
    expect(hostLabelOf(HUB, '100.69.135.95')).toBe('beagle-inspiron');
  });

  it('gives the bare name when the computer has one connection, the address in the tooltip', () => {
    hostIdentity.learn(HUB, 'beagle-inspiron');
    expect(hostLabelOf(HUB)).toBe('beagle-inspiron');
    expect(hostTitleOf(HUB)).toBe('beagle-inspiron · beagle@100.69.135.95:22');
  });

  it('tells two addresses of one computer apart by address', () => {
    hostIdentity.learn(HUB, 'beagle-inspiron');
    hostIdentity.learn('beagle@192.168.1.20:22', 'beagle-inspiron');
    expect(hostLabelOf(HUB)).toBe('beagle-inspiron (100.69.135.95)');
    expect(hostLabelOf('beagle@192.168.1.20:22')).toBe('beagle-inspiron (192.168.1.20)');
    // A list of computers names it once.
    expect(hostComputerOf(HUB)).toBe('beagle-inspiron');
    expect(hostComputerOf('beagle@192.168.1.20:22')).toBe('beagle-inspiron');
  });

  it('matches names whatever their case', () => {
    hostIdentity.learn(HUB, 'beagle-inspiron');
    hostIdentity.learn('beagle@beagle-inspiron.local:22', 'Beagle-Inspiron');
    expect(hostLabelOf(HUB)).toBe('beagle-inspiron (100.69.135.95)');
  });

  it('tells an alias from an address of the same computer', () => {
    hostIdentity.learn('beagle@hub:22', 'beagle-inspiron');
    hostIdentity.learn(HUB, 'beagle-inspiron');
    expect(hostLabelOf('beagle@hub:22')).toBe('beagle-inspiron (hub)');
    expect(hostLabelOf(HUB)).toBe('beagle-inspiron (100.69.135.95)');
  });

  it('puts the user in front only when two users share one host', () => {
    hostIdentity.learn('beagle@build3:22', 'build3');
    hostIdentity.learn('root@build3:22', 'build3');
    expect(hostLabelOf('beagle@build3:22')).toBe('beagle@build3');
    expect(hostLabelOf('root@build3:22')).toBe('root@build3');
  });

  it('names the port when only the port differs', () => {
    hostIdentity.learn('beagle@build3:22', 'build3');
    hostIdentity.learn('beagle@build3:2222', 'build3');
    expect(hostLabelOf('beagle@build3:2222')).toBe('build3 (:2222)');
  });

  it("leaves a renamed connection out of its twins' comparison, and prints the rename", () => {
    hostIdentity.learn(HUB, 'beagle-inspiron');
    hostIdentity.learn('beagle@192.168.1.20:22', 'beagle-inspiron');
    hostNames.rename('beagle@192.168.1.20:22', 'hub (LAN)');
    expect(hostLabelOf('beagle@192.168.1.20:22')).toBe('hub (LAN)');
    expect(hostLabelOf(HUB)).toBe('beagle-inspiron');
  });

  it('pairs a WSL distro with the Windows computer it runs on', () => {
    hostIdentity.learn('local', 'beagle-ab');
    hostIdentity.learn('Ubuntu-24.04', 'beagle-ab (WSL Ubuntu-24.04)');
    hostIdentity.learn('default', 'beagle-ab (WSL)');
    expect(hostLabelOf('local')).toBe('beagle-ab');
    expect(hostLabelOf('Ubuntu-24.04', 'Ubuntu-24.04')).toBe('beagle-ab (WSL Ubuntu-24.04)');
    expect(hostLabelOf('default')).toBe('beagle-ab (WSL)');
    // The name already says the distro; the tooltip does not repeat it.
    expect(hostTitleOf('Ubuntu-24.04')).toBe('beagle-ab (WSL Ubuntu-24.04)');
  });

  it('names this computer, and treats no key as this computer', () => {
    expect(hostLabelOf('local')).toBe('This PC');
    expect(hostLabelOf(null)).toBe('This PC');
    hostIdentity.learn('local', 'beagle-ab');
    expect(hostLabelOf(undefined)).toBe('beagle-ab');
    expect(hostTitleOf('local')).toBe('beagle-ab');
  });

  it('falls back to the alias, then the label, then the address when no name is known', () => {
    expect(hostLabelOf('testuser@beagle-test-ssh:2232', '127.0.0.1')).toBe('beagle-test-ssh');
    expect(hostLabelOf(HUB, 'hub.tailnet.ts.net')).toBe('hub.tailnet.ts.net');
    expect(hostLabelOf(HUB)).toBe('100.69.135.95');
    expect(hostLabelOf('Ubuntu-24.04')).toBe('Ubuntu-24.04');
    expect(hostLabelOf('default')).toBe('WSL');
  });
});

describe('parseSshKey', () => {
  it('reads user, host and port of an SSH key and nothing else', () => {
    expect(parseSshKey('beagle@100.69.135.95:22')).toEqual({ user: 'beagle', host: '100.69.135.95', port: '22' });
    expect(parseSshKey('local')).toBeNull();
    expect(parseSshKey('Ubuntu-24.04')).toBeNull();
    expect(parseSshKey('psremote:ssh:u@h:22')).toBeNull();
  });
});
