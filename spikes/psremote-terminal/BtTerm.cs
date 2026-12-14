// SPIKE. Sent as text over the remoting session and compiled there by Add-Type: nothing is copied to
// the target. Must stay C# 5 (Windows PowerShell 5.1 compiles with the .NET Framework csc).
//
// The terminal is owned by this static table, i.e. by the remoting host process (wsmprovhost.exe),
// NOT by the pipeline that started it. A pipeline is only a way to read or write it, so a pipeline
// that is stopped, lost or never reconnected does not end the program.
//
// Output has absolute byte offsets. A reader names the offset it wants next, so resuming after a
// drop can neither lose nor repeat bytes while they are in the ring; a reader that fell behind the ring is
// told the first offset still held. Input carries a sequence number: a retry of an unacknowledged
// write is applied once.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public sealed class BtTerm {
  static readonly Dictionary<string, BtTerm> Table = new Dictionary<string, BtTerm>();
  public static BtTerm Get(string id) { lock (Table) { BtTerm t; if (!Table.TryGetValue(id, out t)) throw new InvalidOperationException("no terminal " + id); return t; } }
  public static string[] List() { lock (Table) { var k = new string[Table.Count]; Table.Keys.CopyTo(k, 0); return k; } }

  IntPtr _pc, _proc, _job; FileStream _in, _out; readonly object _gate = new object();
  readonly byte[] _ring; long _start, _end, _want; int _wantAt; bool _paced; long _lastSeq; bool _exited; int _code; bool _drained;
  public int Pid; public string Id;

  BtTerm(int ring) { _ring = new byte[ring]; }

  public static BtTerm Start(string id, string commandLine, string cwd, int cols, int rows, int ring, bool job) {
    var t = new BtTerm(ring); t.Id = id;
    SafeFileHandle inR, inW, outR, outW;
    Check(CreatePipe(out inR, out inW, IntPtr.Zero, 0)); Check(CreatePipe(out outR, out outW, IntPtr.Zero, 0));
    int hr = CreatePseudoConsole(Pack(cols, rows), inR, outW, 0, out t._pc);
    if (hr != 0) throw new Win32Exception(hr, "CreatePseudoConsole failed 0x" + hr.ToString("X8"));
    inR.Dispose(); outW.Dispose();
    IntPtr size = IntPtr.Zero; InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
    IntPtr list = Marshal.AllocHGlobal(size);
    try {
      Check(InitializeProcThreadAttributeList(list, 1, 0, ref size));
      Check(UpdateProcThreadAttribute(list, 0, (IntPtr)0x20016, t._pc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
      var si = new STARTUPINFOEX(); si.cb = Marshal.SizeOf(typeof(STARTUPINFOEX)); si.attrs = list;
      si.dwFlags = 0x100; // STARTF_USESTDHANDLES with null handles: never inherit the remoting host's own pipes
      PROCESS_INFORMATION pi;
      Check(CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
        0x80000 | 0x400 | (job ? 4u : 0u), IntPtr.Zero, string.IsNullOrEmpty(cwd) ? null : cwd, ref si, out pi));
      if (job) {
        t._job = CreateJobObjectW(IntPtr.Zero, null); Check(t._job != IntPtr.Zero);
        var li = new JOBLIMIT(); li.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE
        Check(SetInformationJobObject(t._job, 9, ref li, Marshal.SizeOf(typeof(JOBLIMIT))));
        Check(AssignProcessToJobObject(t._job, pi.hProcess)); ResumeThread(pi.hThread);
      }
      CloseHandle(pi.hThread); t._proc = pi.hProcess; t.Pid = pi.pid;
    } finally { DeleteProcThreadAttributeList(list); Marshal.FreeHGlobal(list); }
    t._in = new FileStream(inW, FileAccess.Write, 1); t._out = new FileStream(outR, FileAccess.Read, 1);
    lock (Table) Table.Add(id, t);
    Spawn(t.ReadLoop); Spawn(t.WaitLoop);
    return t;
  }
  static void Spawn(ThreadStart s) { var th = new Thread(s); th.IsBackground = true; th.Start(); }

  void ReadLoop() {
    var buf = new byte[65536];
    try {
      for (;;) {
        int n = _out.Read(buf, 0, buf.Length); if (n <= 0) break;
        lock (_gate) {
          // Pace the program to a reader that is keeping up; let it run free once the reader has gone quiet.
          while (_paced && _end + n - _want > _ring.Length / 2 && unchecked(Environment.TickCount - _wantAt) < 3000) Monitor.Wait(_gate, 250);
          for (int i = 0; i < n; ) { int p = (int)((_end + i) % _ring.Length); int c = Math.Min(n - i, _ring.Length - p); Buffer.BlockCopy(buf, i, _ring, p, c); i += c; }
          _end += n; if (_end - _start > _ring.Length) _start = _end - _ring.Length; // nobody is reading: evict, never stall
          Monitor.PulseAll(_gate);
        }
      }
    } catch (IOException) { } catch (ObjectDisposedException) { }
    lock (_gate) { _drained = true; Monitor.PulseAll(_gate); }
  }
  void WaitLoop() {
    WaitForSingleObject(_proc, 0xFFFFFFFF); int c; GetExitCodeProcess(_proc, out c);
    Thread.Sleep(100); ClosePseudoConsole(_pc); // flushes the last frame, then the out pipe ends
    lock (_gate) { _code = c; _exited = true; Monitor.PulseAll(_gate); }
  }

  // One record: "<offset> <base64>"; "gap <first-held>" when from is older than the ring; "exit <code>"; null = waited, nothing new.
  public string Read(long from, int max, int waitMs) {
    lock (_gate) {
      _want = from; _wantAt = Environment.TickCount; _paced = true; Monitor.PulseAll(_gate);
      if (from >= _end && !(_exited && _drained)) Monitor.Wait(_gate, waitMs);
      if (from < _start) return "gap " + _start;
      if (from < _end) {
        int n = (int)Math.Min(max, _end - from); var b = new byte[n];
        for (int i = 0; i < n; ) { int p = (int)((from + i) % _ring.Length); int c = Math.Min(n - i, _ring.Length - p); Buffer.BlockCopy(_ring, p, b, i, c); i += c; }
        return from + " " + Convert.ToBase64String(b);
      }
      return _exited && _drained ? "exit " + _code : null;
    }
  }
  public static int Length(string rec) { int s = rec.IndexOf(' '); int l = rec.Length - s - 1; int pad = rec.EndsWith("==") ? 2 : rec.EndsWith("=") ? 1 : 0; return l / 4 * 3 - pad; }

  // Output as forwarded engine events. Pipeline output is sent without WSMAN_FLAG_RECEIVE_FLUSH, so WinRM holds
  // small writes ~500 ms; runspace-level messages, which forwarded events are, go out flushed. The sink is a
  // script-supplied delegate so this file needs no reference to System.Management.Automation.
  // At most `window` bytes are sent past what the client acknowledged (0 = unlimited). Without it, a disconnected
  // session fills WinRM's own buffer and the pump blocks inside it.
  // And only while the client has checked in within LeaseMs: WinRM ends a shell 4 minutes after a disconnect if a
  // runspace-level message is left waiting in it (measured), so nothing may be sent to a client that is gone.
  public static int LeaseMs = 10000;
  int _epoch, _leaseAt; long _acked;
  public void Release() { Interlocked.Increment(ref _epoch); lock (_gate) Monitor.PulseAll(_gate); } // before a clean disconnect
  public void Ack(long upTo) { lock (_gate) { _leaseAt = Environment.TickCount; if (upTo > _acked) _acked = upTo; _want = Math.Max(_want, _acked); _wantAt = Environment.TickCount; Monitor.PulseAll(_gate); } }
  public int Pump(Action<string> sink, long from, int max, int window) {
    int me = Interlocked.Increment(ref _epoch); // a newer Pump retires this one
    lock (_gate) { _acked = from; _leaseAt = Environment.TickCount; Monitor.PulseAll(_gate); }
    Spawn(delegate { long o = from; try { while (_epoch == me) {
      if (window > 0) lock (_gate) { if (o - _acked >= window) { Monitor.Wait(_gate, 1000); continue; } }
      if (LeaseMs > 0) lock (_gate) { if (unchecked(Environment.TickCount - _leaseAt) > LeaseMs) { Monitor.Wait(_gate, 1000); continue; } }
      var r = Read(o, max, 1000); if (r == null) continue; if (_epoch != me) break; sink(r);
      if (r[0] == 'g') o = long.Parse(r.Substring(4)); else if (r[0] == 'e') break; else o += Length(r); } } catch (Exception e) { PumpError = e.ToString(); } });
    return me;
  }
  public string PumpError;

  // Returns the last sequence applied. seq 0 = unsequenced.
  public long Write(long seq, string b64) {
    var b = Convert.FromBase64String(b64);
    lock (_in) { if (seq != 0 && seq <= _lastSeq) return _lastSeq; _in.Write(b, 0, b.Length); _in.Flush(); if (seq != 0) _lastSeq = seq; return _lastSeq; }
  }
  public void Resize(int cols, int rows) { int hr = ResizePseudoConsole(_pc, Pack(cols, rows)); if (hr != 0) throw new Win32Exception(hr); }
  public void Kill() { TerminateProcess(_proc, 1); lock (Table) Table.Remove(Id); }
  public string Status() { lock (_gate) return "pid=" + Pid + " start=" + _start + " end=" + _end + " seq=" + _lastSeq + " exited=" + _exited; }

  // ── the pipe: how another process of the same user reaches this terminal (a second remoting shell, or
  // a host in the user's desktop session). One line per request, one per reply. The DACL names this user's
  // SID only, remote clients are refused, and the first instance must be ours (no squatting).
  public void Serve(string name) { Spawn(delegate { ServeLoop(name); }); }
  void ServeLoop(string name) {
    bool first = true; string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
    for (;;) {
      var h = Listen(name, sid, first); first = false;
      var s = new NamedPipeServerStream(PipeDirection.InOut, false, false, h); s.WaitForConnection();
      Spawn(delegate { try { using (s) { var r = new StreamReader(s); var w = new StreamWriter(s); string q;
        while ((q = r.ReadLine()) != null) { w.WriteLine(Handle(q) ?? ""); w.Flush(); } } } catch (IOException) { } });
    }
  }
  string Handle(string q) {
    var a = q.Split(' ');
    try { switch (a[0]) {
      case "R": return Read(long.Parse(a[1]), int.Parse(a[2]), int.Parse(a[3]));
      case "W": return Write(long.Parse(a[1]), a[2]).ToString();
      case "S": Resize(int.Parse(a[1]), int.Parse(a[2])); return "ok";
      case "?": return Status(); } return "err"; } catch (Exception e) { return "err " + e.GetType().Name; }
  }
  static SafePipeHandle Listen(string name, string sid, bool first) {
    var sa = new SECATTR(); sa.n = Marshal.SizeOf(typeof(SECATTR)); int z;
    Check(ConvertStringSecurityDescriptorToSecurityDescriptorW("D:P(A;;GA;;;" + sid + ")", 1, out sa.sd, out z));
    var h = CreateNamedPipeW(@"\\.\pipe\" + name, 3u | (first ? 0x80000u : 0u), 8u, 255, 65536, 65536, 0, ref sa);
    int e = Marshal.GetLastWin32Error(); LocalFree(sa.sd); if (h.IsInvalid) throw new Win32Exception(e); return h;
  }
  public sealed class Client : IDisposable {
    readonly NamedPipeClientStream _s; readonly StreamReader _r; readonly StreamWriter _w;
    public Client(string name) { _s = new NamedPipeClientStream(".", name, PipeDirection.InOut); _s.Connect(5000); _r = new StreamReader(_s); _w = new StreamWriter(_s); }
    public string Ask(string q) { _w.WriteLine(q); _w.Flush(); var l = _r.ReadLine(); if (l == null) throw new EndOfStreamException("host gone"); return l.Length == 0 ? null : l; }
    public void Dispose() { _s.Dispose(); }
  }
  [StructLayout(LayoutKind.Sequential)] struct SECATTR { public int n; public IntPtr sd; public int inherit; }
  [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string s, uint r, out IntPtr sd, out int n);
  [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafePipeHandle CreateNamedPipeW(string n, uint open, uint mode, uint max, uint o, uint i, uint t, ref SECATTR sa);
  [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr p);

  static int Pack(int cols, int rows) { return (rows << 16) | (cols & 0xFFFF); }
  static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
  [StructLayout(LayoutKind.Sequential)] struct STARTUPINFOEX { public int cb; public IntPtr r, desktop, title; public int x, y, cx, cy, ccx, ccy, fill, dwFlags; public short show, r2; public IntPtr r3, hin, hout, herr; public IntPtr attrs; }
  [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int pid, tid; }
  [StructLayout(LayoutKind.Sequential)] struct JOBLIMIT { public long a, b; public uint LimitFlags; public UIntPtr c, d; public uint e; public UIntPtr f; public uint g, h; public ulong i1, i2, i3, i4, i5, i6; public UIntPtr m1, m2, m3, m4; }
  [DllImport("kernel32", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle r, out SafeFileHandle w, IntPtr sa, int size);
  [DllImport("kernel32")] static extern int CreatePseudoConsole(int size, SafeFileHandle i, SafeFileHandle o, uint flags, out IntPtr pc);
  [DllImport("kernel32")] static extern int ResizePseudoConsole(IntPtr pc, int size);
  [DllImport("kernel32")] static extern void ClosePseudoConsole(IntPtr pc);
  [DllImport("kernel32", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr l, int n, int f, ref IntPtr size);
  [DllImport("kernel32", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr l, uint f, IntPtr a, IntPtr v, IntPtr s, IntPtr p, IntPtr r);
  [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(IntPtr l);
  [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
  [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
  [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
  [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr h, int code);
  [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32")] static extern uint ResumeThread(IntPtr h);
  [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr a, string n);
  [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr j, int c, ref JOBLIMIT l, int n);
  [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
}
