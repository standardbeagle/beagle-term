# Spike: terminals over PowerShell remoting

Prototype behind `docs/design/psremote-terminals.md`. Not product code. Run it only on a throwaway Windows VM:
it opens remoting sessions, and some cases kill processes.

- `BtTerm.cs`: the remote half, sent as text and compiled on the target (C# 5).
- `Client.cs`: the client half. `Proxy.cs`: link delay, stall and reset, on the client.
- `gate-vm.sh`: the whole gate on a throwaway VM (`setup.ps1`, then `gate.ps1`). `Holder.cs`, `holder.ps1`, `front.ps1`: the
  connection in a process of its own, with a server that is killed. `gate-client.ps1`: long link faults, one client setting at a time.
- `gate-vm.sh steps`: how long a link fault may last (`steps.ps1`).
- `channels.ps1` latency, `throughput.ps1`, `drop.ps1 <case>` recovery, `life.ps1` + `watch.ps1` lifetimes, `surv.ps1` survival.

Setup: files in `C:\s`; `target.txt` there names the target (default 127.0.0.1), which must be in the client's
TrustedHosts; `admin.clixml` and `user.clixml` hold credentials made with `Export-Clixml`. Never commit those.
