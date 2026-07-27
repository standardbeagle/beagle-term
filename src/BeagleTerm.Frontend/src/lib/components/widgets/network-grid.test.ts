import { describe, it, expect } from 'vitest';
import {
  detectViewType,
  columnsForView,
  viewLabel,
  stateColor,
  formatBytes,
  formatSpeed,
  rttBarWidth,
  computeMaxRtt,
  getSortValue,
  sortIndicator,
  sortItems,
  connectionColumns,
  listenerColumns,
  interfaceColumns,
  pingColumns,
  tracerouteColumns,
  portTestColumns,
} from './network-grid';

describe('detectViewType', () => {
  it('returns "connection" for empty items', () => {
    expect(detectViewType([])).toBe('connection');
  });

  it('returns "connection" when first item has LocalPort and RemoteAddress', () => {
    const items = [{ LocalPort: 443, RemoteAddress: '10.0.0.1', Protocol: 'TCP' }];
    expect(detectViewType(items)).toBe('connection');
  });

  it('returns "listener" when first item has ServiceName but no RemoteAddress', () => {
    const items = [{ ServiceName: 'nginx', Port: 80, Address: '0.0.0.0' }];
    expect(detectViewType(items)).toBe('listener');
  });

  it('returns "interface" when first item has MacAddress and BytesSent', () => {
    const items = [{ MacAddress: 'AA:BB:CC:DD:EE:FF', BytesSent: 1024 }];
    expect(detectViewType(items)).toBe('interface');
  });

  it('returns "ping" when first item has RoundtripMs and Sequence', () => {
    const items = [{ RoundtripMs: 12.5, Sequence: 1, Target: '8.8.8.8' }];
    expect(detectViewType(items)).toBe('ping');
  });

  it('returns "traceroute" when first item has HopNumber', () => {
    const items = [{ HopNumber: 1, Address: '192.168.1.1' }];
    expect(detectViewType(items)).toBe('traceroute');
  });

  it('returns "portTest" when first item has IsOpen', () => {
    const items = [{ IsOpen: true, Host: 'example.com', Port: 443 }];
    expect(detectViewType(items)).toBe('portTest');
  });

  it('returns "connection" as fallback for unrecognized item shape', () => {
    const items = [{ someUnknownField: 42 }];
    expect(detectViewType(items)).toBe('connection');
  });

  it('distinguishes listener from connection when both have ServiceName', () => {
    const listener = [{ ServiceName: 'http', Port: 80, Address: '0.0.0.0' }];
    expect(detectViewType(listener)).toBe('listener');

    const connection = [{ ServiceName: 'http', LocalPort: 80, RemoteAddress: '10.0.0.1' }];
    expect(detectViewType(connection)).toBe('connection');
  });
});

describe('columnsForView', () => {
  it('returns connectionColumns for "connection"', () => {
    expect(columnsForView('connection')).toBe(connectionColumns);
  });

  it('returns listenerColumns for "listener"', () => {
    expect(columnsForView('listener')).toBe(listenerColumns);
  });

  it('returns interfaceColumns for "interface"', () => {
    expect(columnsForView('interface')).toBe(interfaceColumns);
  });

  it('returns pingColumns for "ping"', () => {
    expect(columnsForView('ping')).toBe(pingColumns);
  });

  it('returns tracerouteColumns for "traceroute"', () => {
    expect(columnsForView('traceroute')).toBe(tracerouteColumns);
  });

  it('returns portTestColumns for "portTest"', () => {
    expect(columnsForView('portTest')).toBe(portTestColumns);
  });

  it('connection columns have 5 entries', () => {
    expect(connectionColumns).toHaveLength(5);
  });

  it('listener columns have 5 entries', () => {
    expect(listenerColumns).toHaveLength(5);
  });

  it('interface columns have 8 entries', () => {
    expect(interfaceColumns).toHaveLength(8);
  });

  it('ping columns have 5 entries', () => {
    expect(pingColumns).toHaveLength(5);
  });

  it('traceroute columns have 5 entries', () => {
    expect(tracerouteColumns).toHaveLength(5);
  });

  it('portTest columns have 6 entries', () => {
    expect(portTestColumns).toHaveLength(6);
  });
});

describe('viewLabel', () => {
  it('returns "connections" for connection', () => {
    expect(viewLabel('connection')).toBe('connections');
  });

  it('returns "listeners" for listener', () => {
    expect(viewLabel('listener')).toBe('listeners');
  });

  it('returns "interfaces" for interface', () => {
    expect(viewLabel('interface')).toBe('interfaces');
  });

  it('returns "ping results" for ping', () => {
    expect(viewLabel('ping')).toBe('ping results');
  });

  it('returns "hops" for traceroute', () => {
    expect(viewLabel('traceroute')).toBe('hops');
  });

  it('returns "port tests" for portTest', () => {
    expect(viewLabel('portTest')).toBe('port tests');
  });
});

describe('stateColor', () => {
  it('returns green for Established', () => {
    expect(stateColor('Established')).toContain('#22c55e');
  });

  it('returns blue for Listen', () => {
    expect(stateColor('Listen')).toContain('#3b82f6');
  });

  it('returns muted for TimeWait', () => {
    expect(stateColor('TimeWait')).toContain('#9ca3af');
  });

  it('returns orange for CloseWait', () => {
    expect(stateColor('CloseWait')).toContain('#f97316');
  });

  it('returns yellow for SynSent', () => {
    expect(stateColor('SynSent')).toContain('#eab308');
  });

  it('returns yellow for SynReceived', () => {
    expect(stateColor('SynReceived')).toContain('#eab308');
  });

  it('returns muted for FinWait1', () => {
    expect(stateColor('FinWait1')).toContain('#9ca3af');
  });

  it('returns muted for Unknown', () => {
    expect(stateColor('Unknown')).toContain('#9ca3af');
  });

  it('returns muted for unrecognized state', () => {
    expect(stateColor('SomethingElse')).toContain('#9ca3af');
  });
});

describe('formatBytes', () => {
  it('returns "0 B" for zero', () => {
    expect(formatBytes(0)).toBe('0 B');
  });

  it('returns "0 B" for NaN', () => {
    expect(formatBytes('abc')).toBe('0 B');
  });

  it('returns "0 B" for null', () => {
    expect(formatBytes(null)).toBe('0 B');
  });

  it('formats small byte values', () => {
    expect(formatBytes(512)).toBe('512 B');
  });

  it('formats kilobytes', () => {
    expect(formatBytes(1024)).toBe('1.0 KB');
    expect(formatBytes(1536)).toBe('1.5 KB');
  });

  it('formats megabytes', () => {
    expect(formatBytes(1048576)).toBe('1.0 MB');
    expect(formatBytes(5242880)).toBe('5.0 MB');
  });

  it('formats gigabytes', () => {
    expect(formatBytes(1073741824)).toBe('1.0 GB');
    expect(formatBytes(2147483648)).toBe('2.0 GB');
  });
});

describe('formatSpeed', () => {
  it('returns "-" for zero', () => {
    expect(formatSpeed(0)).toBe('-');
  });

  it('returns "-" for negative', () => {
    expect(formatSpeed(-100)).toBe('-');
  });

  it('returns "-" for NaN', () => {
    expect(formatSpeed('abc')).toBe('-');
  });

  it('formats megabits', () => {
    expect(formatSpeed(100_000_000)).toBe('100 Mbps');
  });

  it('formats gigabits', () => {
    expect(formatSpeed(1_000_000_000)).toBe('1 Gbps');
    expect(formatSpeed(10_000_000_000)).toBe('10 Gbps');
  });
});

describe('rttBarWidth', () => {
  it('returns 0 for NaN rtt', () => {
    expect(rttBarWidth('abc', 100)).toBe(0);
  });

  it('returns 0 for zero rtt', () => {
    expect(rttBarWidth(0, 100)).toBe(0);
  });

  it('returns 0 for negative rtt', () => {
    expect(rttBarWidth(-5, 100)).toBe(0);
  });

  it('returns 0 when maxRtt is zero', () => {
    expect(rttBarWidth(50, 0)).toBe(0);
  });

  it('returns 0 when maxRtt is negative', () => {
    expect(rttBarWidth(50, -10)).toBe(0);
  });

  it('calculates percentage correctly', () => {
    expect(rttBarWidth(50, 100)).toBe(50);
    expect(rttBarWidth(25, 100)).toBe(25);
  });

  it('caps at 100%', () => {
    expect(rttBarWidth(150, 100)).toBe(100);
  });

  it('returns 100 when rtt equals maxRtt', () => {
    expect(rttBarWidth(200, 200)).toBe(100);
  });
});

describe('computeMaxRtt', () => {
  it('returns 1 for empty items', () => {
    expect(computeMaxRtt([])).toBe(1);
  });

  it('returns 1 when no items have RoundtripMs', () => {
    expect(computeMaxRtt([{ Sequence: 1 }])).toBe(1);
  });

  it('returns the maximum RoundtripMs value', () => {
    const items = [
      { RoundtripMs: 10 },
      { RoundtripMs: 50 },
      { RoundtripMs: 25 },
    ];
    expect(computeMaxRtt(items)).toBe(50);
  });

  it('ignores non-numeric RoundtripMs values', () => {
    const items = [
      { RoundtripMs: 10 },
      { RoundtripMs: null },
      { RoundtripMs: 30 },
    ];
    expect(computeMaxRtt(items)).toBe(30);
  });
});

describe('getSortValue', () => {
  it('returns LocalPort for connection "Local" column', () => {
    const item = { LocalPort: 443, LocalAddress: '0.0.0.0' };
    expect(getSortValue(item, 'Local', 'connection')).toBe(443);
  });

  it('returns RemotePort for connection "Remote" column', () => {
    const item = { RemotePort: 80, RemoteAddress: '10.0.0.1' };
    expect(getSortValue(item, 'Remote', 'connection')).toBe(80);
  });

  it('returns 0 for connection "Remote" when RemotePort is null', () => {
    const item = { RemotePort: null, RemoteAddress: null };
    expect(getSortValue(item, 'Remote', 'connection')).toBe(0);
  });

  it('returns ProcessName for connection "Process" column', () => {
    const item = { ProcessName: 'chrome', ProcessId: 1234 };
    expect(getSortValue(item, 'Process', 'connection')).toBe('chrome');
  });

  it('returns empty string for connection "Process" when ProcessName is null', () => {
    const item = { ProcessName: null, ProcessId: 1234 };
    expect(getSortValue(item, 'Process', 'connection')).toBe('');
  });

  it('returns ProcessName for listener "Process" column', () => {
    const item = { ProcessName: 'nginx', ProcessId: 100 };
    expect(getSortValue(item, 'Process', 'listener')).toBe('nginx');
  });

  it('returns empty string for listener "Process" when ProcessName is null', () => {
    const item = { ProcessName: null };
    expect(getSortValue(item, 'Process', 'listener')).toBe('');
  });

  it('returns sum of ErrorsIn + ErrorsOut for interface "Errors" column', () => {
    const item = { ErrorsIn: 3, ErrorsOut: 7 };
    expect(getSortValue(item, 'Errors', 'interface')).toBe(10);
  });

  it('returns 0 when ErrorsIn/ErrorsOut are missing for interface "Errors"', () => {
    expect(getSortValue({}, 'Errors', 'interface')).toBe(0);
  });

  it('returns direct property value for non-special columns', () => {
    const item = { Protocol: 'TCP' };
    expect(getSortValue(item, 'Protocol', 'connection')).toBe('TCP');
  });

  it('returns undefined for missing property on non-special columns', () => {
    expect(getSortValue({}, 'Protocol', 'ping')).toBeUndefined();
  });
});

describe('sortIndicator', () => {
  it('returns empty string when column is not the sort column', () => {
    expect(sortIndicator('Name', 'Port', 'asc')).toBe('');
  });

  it('returns empty string when sortColumn is null', () => {
    expect(sortIndicator(null, 'Name', 'asc')).toBe('');
  });

  it('returns up arrow for ascending sort', () => {
    expect(sortIndicator('Port', 'Port', 'asc')).toBe(' \u25B2');
  });

  it('returns down arrow for descending sort', () => {
    expect(sortIndicator('Port', 'Port', 'desc')).toBe(' \u25BC');
  });
});

describe('sortItems', () => {
  it('returns items unchanged when sortColumn is null', () => {
    const items = [{ Protocol: 'UDP' }, { Protocol: 'TCP' }];
    expect(sortItems(items, null, 'asc', 'connection')).toBe(items);
  });

  it('sorts strings ascending', () => {
    const items = [
      { Protocol: 'UDP' },
      { Protocol: 'TCP' },
      { Protocol: 'ICMP' },
    ];
    const sorted = sortItems(items, 'Protocol', 'asc', 'connection');
    expect(sorted.map((i) => i.Protocol)).toEqual(['ICMP', 'TCP', 'UDP']);
  });

  it('sorts strings descending', () => {
    const items = [
      { Protocol: 'UDP' },
      { Protocol: 'TCP' },
      { Protocol: 'ICMP' },
    ];
    const sorted = sortItems(items, 'Protocol', 'desc', 'connection');
    expect(sorted.map((i) => i.Protocol)).toEqual(['UDP', 'TCP', 'ICMP']);
  });

  it('sorts numbers ascending', () => {
    const items = [{ Port: 443 }, { Port: 80 }, { Port: 8080 }];
    const sorted = sortItems(items, 'Port', 'asc', 'listener');
    expect(sorted.map((i) => i.Port)).toEqual([80, 443, 8080]);
  });

  it('sorts numbers descending', () => {
    const items = [{ Port: 443 }, { Port: 80 }, { Port: 8080 }];
    const sorted = sortItems(items, 'Port', 'desc', 'listener');
    expect(sorted.map((i) => i.Port)).toEqual([8080, 443, 80]);
  });

  it('sorts booleans', () => {
    const items = [
      { IsUp: false, Name: 'lo' },
      { IsUp: true, Name: 'eth0' },
      { IsUp: false, Name: 'wlan0' },
    ];
    const sorted = sortItems(items, 'IsUp', 'desc', 'interface');
    expect(sorted[0].IsUp).toBe(true);
  });

  it('does not mutate the original array', () => {
    const items = [{ Port: 443 }, { Port: 80 }];
    const original = [...items];
    sortItems(items, 'Port', 'asc', 'listener');
    expect(items).toEqual(original);
  });

  it('handles null values by pushing them to the end in ascending order', () => {
    const items = [
      { Port: 80 },
      { Port: null },
      { Port: 443 },
    ];
    const sorted = sortItems(items, 'Port', 'asc', 'listener');
    expect(sorted[0].Port).toBe(80);
    expect(sorted[1].Port).toBe(443);
    expect(sorted[2].Port).toBeNull();
  });

  it('uses getSortValue for connection Local column', () => {
    const items = [
      { LocalPort: 8080, LocalAddress: '0.0.0.0' },
      { LocalPort: 80, LocalAddress: '0.0.0.0' },
      { LocalPort: 443, LocalAddress: '0.0.0.0' },
    ];
    const sorted = sortItems(items, 'Local', 'asc', 'connection');
    expect(sorted.map((i) => i.LocalPort)).toEqual([80, 443, 8080]);
  });

  it('uses getSortValue for interface Errors column', () => {
    const items = [
      { ErrorsIn: 5, ErrorsOut: 10, Name: 'eth0' },
      { ErrorsIn: 0, ErrorsOut: 1, Name: 'lo' },
      { ErrorsIn: 3, ErrorsOut: 3, Name: 'wlan0' },
    ];
    const sorted = sortItems(items, 'Errors', 'asc', 'interface');
    expect(sorted.map((i) => i.Name)).toEqual(['lo', 'wlan0', 'eth0']);
  });
});
