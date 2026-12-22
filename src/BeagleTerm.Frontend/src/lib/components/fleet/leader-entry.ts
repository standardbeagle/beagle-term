/** Fleet's command in the leader's tree (leader/tree.ts); App.svelte collects this file. */
import { contributeLeaderGroup } from '$lib/leader/tree';
import { fleetPanel } from '$lib/stores/fleet-allocation.svelte';

contributeLeaderGroup({
  id: 'agents', label: 'agents', mnemonic: 'a',
  items: [{ id: 'fleet:open', label: 'Fleet', detail: 'Machines, leases and runs', mnemonic: 'f', seed: 10, run: () => fleetPanel.open() }],
});
