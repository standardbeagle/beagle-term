/**
 * `host:resources` — what every host this window is connected to is using, measured by that host's own
 * session server (`procinfo.host`), grouped by the physical machine the hosts share. Figures a host could
 * not read are absent, never zero.
 */

export interface HostContainer {
  id: string;
  name: string;
  /** Busy cores (1 = one core fully busy). */
  cpuCores?: number | null;
  memMb?: number | null;
  /** The container's CPU limit in cores; absent = no limit. */
  cpuLimitCores?: number | null;
  memLimitMb?: number | null;
  /** No CPU limit: it competes with everything else on the host. */
  uncapped: boolean;
}

export interface HostContainers {
  runtime: string;
  measuredAtMs: number;
  items: HostContainer[];
}

export interface HostProcessUse {
  pid: number;
  name: string;
  cpuCores: number;
  memMb: number;
}

export interface HostReading {
  hostname: string;
  os: string;
  /** The distro, when this host is a WSL VM. */
  wsl?: string | null;
  logicalCores: number;
  memTotalMb?: number | null;
  cpuCores?: number | null;
  memUsedMb?: number | null;
  measuredAtMs: number;
  processes: HostProcessUse[];
  containers?: HostContainers | null;
  /** Linux PSI avg60 (percent of the last minute tasks waited), or Windows' processor queue. */
  pressure?: HostPressure | null;
  /** Each physical disk's busy share of the sample window (and its queue, on Windows). */
  disks?: HostDiskIo[] | null;
  /** The volumes that matter on this host, with the daemon's verdict on each. */
  volumes?: HostVolume[] | null;
  /** What the daemon judged wrong (HostHealth.cs); absent when all is well. */
  alerts?: HostAlert[] | null;
}

export interface HostPressure {
  cpuSome?: number | null;
  memorySome?: number | null;
  memoryFull?: number | null;
  ioSome?: number | null;
  ioFull?: number | null;
  processorQueue?: number | null;
}

export interface HostDiskIo {
  name: string;
  busyPercent?: number | null;
  queue?: number | null;
}

export interface HostVolume {
  mount: string;
  totalMb: number;
  freeMb: number;
  level: 'ok' | 'warning' | 'error' | string;
}

export interface HostAlert {
  kind: 'cpu' | 'memory' | 'io' | 'disk' | string;
  level: 'warning' | 'error' | string;
  reason: string;
}

export interface HostRowWire {
  key: string;
  label: string;
  kind: string;
  thisComputer: boolean;
  reading?: HostReading | null;
  error?: string | null;
  /** This computer's own use when its figures include its WSL VMs (Windows): its use less the distros'. */
  ownCpuCores?: number | null;
  ownMemUsedMb?: number | null;
}

export interface HostMachineWire {
  name: string;
  capCores?: number | null;
  capMemMb?: number | null;
  rows: HostRowWire[];
}

export interface HostResourcesReply {
  machines: HostMachineWire[];
}
