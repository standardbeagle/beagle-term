// SPIKE. A TCP relay run on the client machine: adds delay each way, can blackhole or cut the link on command,
// and counts bytes. Mode file: "ok" | "stall" | "cut"; ms from argv.
using System; using System.IO; using System.Net; using System.Net.Sockets; using System.Threading; using System.Threading.Tasks; using System.Threading.Channels;
public static class Proxy {
  static volatile string mode = "ok"; static long up, down;
  public static void Run(int port, string host, int rport, int delayMs, string file) {
    timeBeginPeriod(1);
    File.WriteAllText(file, "ok"); var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    new Thread(() => { while (true) { try { mode = File.ReadAllText(file).Trim(); File.WriteAllText(file + ".stat", up + " " + down); } catch (IOException) { } Thread.Sleep(50); } }) { IsBackground = true }.Start();
    while (true) { var c = l.AcceptTcpClient(); if (mode != "ok") { c.Client.LingerState = new LingerOption(true, 0); c.Close(); continue; }
      TcpClient s; try { s = new TcpClient(host, rport); } catch (SocketException) { c.Close(); continue; }
      c.NoDelay = s.NoDelay = true; Pump(c, s, delayMs, true); Pump(s, c, delayMs, false); }
  }
  static void Pump(TcpClient a, TcpClient b, int d, bool isUp) {
    var q = Channel.CreateBounded<(long, byte[])>(4096);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    new Thread(() => { var buf = new byte[65536]; try { while (true) { int n = a.GetStream().Read(buf); if (n <= 0) break; if (isUp) Interlocked.Add(ref up, n); else Interlocked.Add(ref down, n); q.Writer.WriteAsync((sw.ElapsedMilliseconds + d, buf.AsSpan(0, n).ToArray())).AsTask().Wait(); } } catch { } q.Writer.TryComplete(); }) { IsBackground = true }.Start();
    new Thread(() => { try { while (q.Reader.WaitToReadAsync().AsTask().Result) while (q.Reader.TryRead(out var x)) {
        long w = x.Item1 - sw.ElapsedMilliseconds; if (w > 0) Thread.Sleep((int)w);
        while (mode == "stall") Thread.Sleep(20);
        if (mode == "cut") { a.Client.LingerState = b.Client.LingerState = new LingerOption(true, 0); break; }
        b.GetStream().Write(x.Item2); } } catch { } try { a.Close(); b.Close(); } catch { } }) { IsBackground = true }.Start();
  }
  [System.Runtime.InteropServices.DllImport("winmm")] static extern uint timeBeginPeriod(uint p);
}
