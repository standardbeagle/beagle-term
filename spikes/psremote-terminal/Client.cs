// SPIKE. The client half: what BeagleTerm's daemon would do. A RunspacePool is ONE WinRM shell (one wsmprovhost)
// that runs several pipelines at once: one streams output, one carries input, short ones resize and ask.
using System; using System.Collections.Generic; using System.Diagnostics; using System.IO; using System.Linq; using System.Text; using System.Threading;
using System.Management.Automation; using System.Management.Automation.Runspaces;
public sealed class Remote : IDisposable {
  public const string StreamScript = @"param($id,$from,$max) $t=[BtTerm]::Get($id); $o=[long]$from
while($true){ $r=$t.Read($o,$max,1000); if($null -eq $r){continue}; $r; if($r[0] -eq 'g'){$o=[long]$r.Substring(4)} elseif($r[0] -eq 'e'){break} else{$o+=[BtTerm]::Length($r)} }";
  public const string InputScript = @"param($id) begin{$t=[BtTerm]::Get($id)} process{ $a=$_.Split(' '); [void]$t.Write([long]$a[0],$a[1]) }";
  public RunspacePool Pool; public long Offset; public long Seq; public int Gaps, Holes; public string End; public Exception StreamError;
  public FileStream Log; readonly object gate = new object(); PSDataCollection<PSObject> input; PowerShell inputPs, streamPs;
  public long Bytes; public readonly ManualResetEventSlim Got = new(false); public long LastTicks; public StringBuilder Tail = new();

  public static WSManConnectionInfo Info(string host, int port, string config, PSCredential c, int idleMs, string buffering) {
    var i = new WSManConnectionInfo(false, host, port, "/wsman", "http://schemas.microsoft.com/powershell/" + config, c);
    if (idleMs > 0) i.IdleTimeout = idleMs; if (!string.IsNullOrEmpty(buffering)) i.OutputBufferingMode = Enum.Parse<OutputBufferingMode>(buffering);
    i.OpenTimeout = 60000; return i; }
  public void Open(RunspaceConnectionInfo i) { Pool = RunspaceFactory.CreateRunspacePool(1, 5, i); Pool.Open(); }
  public List<PSObject> Run(string script, params object[] args) {
    using var ps = PowerShell.Create(); ps.RunspacePool = Pool; ps.AddScript(script); foreach (var a in args) ps.AddArgument(a);
    var r = ps.Invoke().ToList(); if (ps.HadErrors) throw new Exception(string.Join("; ", ps.Streams.Error.Select(e => e.ToString()))); return r; }
  public void Stream(string id, int max = 32768) {
    var ps = PowerShell.Create(); ps.RunspacePool = Pool; ps.AddScript(StreamScript).AddArgument(id).AddArgument(Offset).AddArgument(max);
    var o = new PSDataCollection<PSObject>(); o.DataAdded += (s, e) => { foreach (var x in o.ReadAll()) Take(x.ToString()); };
    ps.InvocationStateChanged += (s, e) => { if (e.InvocationStateInfo.State is PSInvocationState.Failed) StreamError = e.InvocationStateInfo.Reason; };
    streamPs = ps; ps.BeginInvoke<PSObject, PSObject>(null, o); }
  public void Take(string r) { lock (gate) {
      if (r[0] == 'g') { Gaps++; Offset = long.Parse(r.Substring(4)); return; }
      if (r[0] == 'e') { End = r; Got.Set(); return; }
      int s = r.IndexOf(' '); long off = long.Parse(r.AsSpan(0, s)); var b = Convert.FromBase64String(r.Substring(s + 1));
      if (off + b.Length <= Offset) return;                               // a repeat from a resumed pipeline
      if (off > Offset) { Holes++; return; }                              // lost in flight: never throw here (it breaks the runspace); Repump asks again
      int skip = (int)(Offset - off); Log?.Write(b, skip, b.Length - skip); Log?.Flush();
      Offset += b.Length - skip; Bytes += b.Length - skip; LastTicks = Stopwatch.GetTimestamp(); Got.Set(); } }
  public void OpenInput(string id) { input = new PSDataCollection<PSObject>(); inputPs = PowerShell.Create(); inputPs.RunspacePool = Pool; inputPs.AddScript(InputScript).AddArgument(id); inputPs.BeginInvoke<PSObject, PSObject>(input, new PSDataCollection<PSObject>()); }
  public string InputState() => inputPs?.InvocationStateInfo.State + " " + inputPs?.InvocationStateInfo.Reason?.Message;
  public string StreamState() => streamPs?.InvocationStateInfo.State + " " + streamPs?.InvocationStateInfo.Reason?.Message;
  public void TypePipe(string s) => input.Add(PSObject.AsPSObject(++Seq + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(s))));
  public void TypeCall(string id, string s) => Run("param($i,$q,$b) $null=[BtTerm]::Get($i).Write($q,$b)", id, ++Seq, Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
  public double[] Latency(Action<string> type, int n, int gapMs) {
    var l = new List<double>(); for (int i = 0; i < n; i++) { Got.Reset(); long t = Stopwatch.GetTimestamp(); type(((char)('a' + i % 26)).ToString());
      if (!Got.Wait(10000)) { l.Add(double.NaN); continue; } l.Add(Stopwatch.GetElapsedTime(t, LastTicks).TotalMilliseconds); Thread.Sleep(gapMs); } return l.ToArray(); }
  public static string Stats(double[] d) { var ok = d.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray(); if (ok.Length == 0) return "no echoes"; return $"n={ok.Length} lost={d.Length - ok.Length} p50={ok[ok.Length / 2]:F1} p95={ok[(int)(ok.Length * .95)]:F1} max={ok[^1]:F1} ms"; }
  // ── output channels compared by the spike ──
  public Runspace Rs;
  // One dedicated Runspace: events carry output, its single pipeline slot carries input.
  public const string PumpScript = @"param($id,$from,$max,$src,$win=262144)
$e=[runspace]::DefaultRunspace.Events
if(-not (Get-EventSubscriber -SourceIdentifier $src -ErrorAction SilentlyContinue)){ Register-EngineEvent -SourceIdentifier $src -Forward }
if(-not ('BtSink' -as [type])){ Add-Type -ReferencedAssemblies ([psobject].Assembly.Location) -TypeDefinition 'using System; using System.Management.Automation; public static class BtSink { public static Action<string> To(PSEventManager m, string src) { return delegate(string r) { m.GenerateEvent(src, null, new object[] { r }, null, true, false); }; } }' }
[void][BtTerm]::Get($id).Pump([BtSink]::To($e,$src),$from,$max,$win)";
  public void OpenRunspace(RunspaceConnectionInfo i) { Rs = RunspaceFactory.CreateRunspace(i); Rs.Open(); Watch(); }
  public void Watch() { Rs.Events.ReceivedEvents.PSEventReceived += (s, e) => { if (e.SourceIdentifier.StartsWith("bt.")) Take(e.SourceArgs[0].ToString()); }; }
  public List<PSObject> RunRs(string script, params object[] args) { lock (runGate) { using var ps = PowerShell.Create(); ps.Runspace = Rs; ps.AddScript(script); foreach (var a in args) ps.AddArgument(a);
    var r = ps.Invoke().ToList(); if (ps.HadErrors) throw new Exception(string.Join("; ", ps.Streams.Error.Select(e => e.ToString()))); return r; } }
  public void OpenInputRs(string id) { input = new PSDataCollection<PSObject>(); inputPs = PowerShell.Create(); inputPs.Runspace = Rs; inputPs.AddScript(InputScript).AddArgument(id); inputPs.BeginInvoke<PSObject, PSObject>(input, new PSDataCollection<PSObject>()); }
  public void CloseInput() { if (input == null) return; input.Complete(); for (int i = 0; i < 100 && inputPs.InvocationStateInfo.State == PSInvocationState.Running; i++) Thread.Sleep(50); input = null; }
  public void TypeCallRs(string id, string s) => RunRs("param($i,$q,$b) $null=[BtTerm]::Get($i).Write($q,$b)", id, ++Seq, Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
  // Long poll: each read is its own pipeline and ends as soon as there is output (completion is sent at once).
  // Acknowledge from one worker, never from the event callback (that thread is the transport's).
  // Watches for holes and asks the pump to start again at the last good byte.
  public int Repumps; public void AutoRepump(string id) { new Thread(() => { int seen = Holes; while (End == null) { Thread.Sleep(100); if (Holes == seen || Rs.RunspaceStateInfo.State != RunspaceState.Opened) continue; seen = Holes;
      try { RunRs(PumpScript, id, Offset, 32768, "bt." + id, 262144); acked = Offset; Repumps++; seen = Holes; } catch { } } }) { IsBackground = true }.Start(); }
  public int AckErrors; long acked, ackAt; public volatile bool Leaving; public void AutoAck(string id, int every = 65536) { acked = Offset; new Thread(() => { while (End == null && !Leaving) { Thread.Sleep(5); long o = Offset; if (o - acked < every && Environment.TickCount64 - ackAt < 3000) continue;
      if (Rs.RunspaceStateInfo.State != RunspaceState.Opened) { Thread.Sleep(200); continue; }
      lock (runGate) { try { RunRs("param($i,$o) [BtTerm]::Get($i).Ack($o)", id, o); acked = o; ackAt = Environment.TickCount64; } catch { AckErrors++; Thread.Sleep(100); } } } }) { IsBackground = true }.Start(); }
  public void Leave(string id) { Leaving = true; RunRs("param($i) [BtTerm]::Get($i).Release()", id); Rs.Disconnect(); }
  readonly object runGate = new();
  public readonly List<string> Events = new(); readonly Stopwatch clock = Stopwatch.StartNew();
  public void Note(string s) { lock (Events) Events.Add($"[{DateTime.Now:HH:mm:ss.f}] {s}"); }
  public string[] Notes() { lock (Events) { var a = Events.ToArray(); Events.Clear(); return a; } }
  public void WatchState() { Rs.StateChanged += (s, e) => Note($"runspace {e.RunspaceStateInfo.State} {e.RunspaceStateInfo.Reason?.GetType().Name}: {e.RunspaceStateInfo.Reason?.Message.Split('.')[0]}"); }
  public static Runspace Find(RunspaceConnectionInfo i, Guid id) => Runspace.GetRunspaces(i).FirstOrDefault(r => r.InstanceId == id);
  public static string Listing(RunspaceConnectionInfo i) => string.Join(", ", Runspace.GetRunspaces(i).Select(r => r.InstanceId.ToString("N")[..6] + "=" + r.RunspaceStateInfo.State + "/" + r.RunspaceAvailability));
  public void Adopt(Runspace r) { Rs = r; Watch(); }
  // One sequenced write, retried with the SAME number until acknowledged: applied exactly once.
  public string TrySend(string id, long seq, string s, int timeoutMs) {
    var ps = PowerShell.Create(); ps.Runspace = Rs; ps.AddScript("param($i,$q,$b) [BtTerm]::Get($i).Write($q,$b)").AddArgument(id).AddArgument(seq).AddArgument(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
    try { var a = ps.BeginInvoke(); if (!a.AsyncWaitHandle.WaitOne(timeoutMs)) return "timeout"; var r = ps.EndInvoke(a); return r.Count > 0 ? "ack " + r[0] : "no reply"; } catch (Exception e) { return e.GetType().Name + ": " + e.Message.Split('.')[0]; } }
  public void LongPoll(string id, int max, CancellationToken ct) { new Thread(() => { try { while (!ct.IsCancellationRequested) foreach (var r in Run("param($i,$o,$m) [BtTerm]::Get($i).Read($o,$m,20000)", id, Offset, max)) if (r != null) Take(r.ToString()); } catch (Exception e) { StreamError = e; } }) { IsBackground = true }.Start(); }
  // Closing a runspace with an OPEN input collection crashes the process (NRE in the SDK's native callback): complete it first.
  public void Dispose() { try { CloseInput(); } catch { } try { Rs?.Dispose(); } catch { } try { Pool?.Dispose(); } catch { } }
}
