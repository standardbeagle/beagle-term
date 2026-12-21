/**
 * How many workers a vitest run gets (vite.config.ts `maxWorkers`).
 *
 * - A fleet booking (`FLEET_RUN_CORES`) is a limit, not a hint: the run gets at most that many.
 * - Otherwise the machine's own answer. `os.availableParallelism()` already honours the cgroup's
 *   CPU quota (`cpu.max`) on Linux, so a container or a systemd scope is sized by its quota, not by
 *   the host's CPU count (measured: 4 for a 4.5-core quota on a 32-CPU runner).
 * - Never more than `cap` (4), because the hub runs builds beside it (see vite.config.ts).
 */
export function vitestMaxWorkers(bookedCores: string | undefined, availableParallelism: number, cap = 4): number {
  const booked = Number(bookedCores);
  const room = Number.isFinite(booked) && booked >= 1 ? Math.floor(booked) : availableParallelism;
  return Math.max(1, Math.min(cap, room));
}
