/** The containers each connected host stops when nobody uses them (`container:list`). */
import { createHostDutyStore } from './host-duty.svelte';
import type { ContainerStopMode, ContainerStopsHost } from '$lib/types/container-stops';

const duty = createHostDutyStore<ContainerStopsHost>('container:list');

export const containerStopsStore = {
  get hosts() { return duty.hosts; },
  start: duty.start,
  refresh: duty.refresh,
  set: (hostKey: string, change: { mode?: ContainerStopMode; limit?: number }) => duty.act('container:setting', hostKey, change),
  stopIdle: (hostKey: string) => duty.act('container:stopIdle', hostKey),
  startAgain: (hostKey: string, name: string) => duty.act('container:start', hostKey, { name }),
  resetForTests: duty.resetForTests
};
