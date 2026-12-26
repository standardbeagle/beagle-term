// SPIKE. The connection held by a process of its own on the user's PC, as the PTY host does for local terminals.
// The holder owns the runspace and keeps every byte it received; the "server" (front.ps1) comes and goes over a local pipe.
// Holder to front: long lastSeq once, then frames: 1 = output bytes, 2 = the answer to a key. Front to holder: long offset once,
// then "k" + text (a key) or "v" (stop the program and verify).
using System; using System.IO; using System.IO.Pipes; using System.Text; using System.Threading;
public static class Holder {
  const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
  public static volatile bool VerifyAsked; public static int Fronts;
  public static void Serve(Remote r, string pipe, string log) { new Thread(() => { while (true) {
      using var s = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
      s.WaitForConnection(); Interlocked.Increment(ref Fronts); r.Note("a front connected");
      try { One(r, s, log); } catch (Exception e) { r.Note("front gone: " + e.GetType().Name); } } }) { IsBackground = true }.Start(); }
  static void One(Remote r, NamedPipeServerStream s, string log) {
    var read = new BinaryReader(s, Encoding.UTF8, true); long from = read.ReadInt64(); var w = new BinaryWriter(s, Encoding.UTF8, true); w.Write(r.Seq); w.Flush();
    new Thread(() => { try { using var f = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); f.Position = from; var b = new byte[32768];
        while (s.IsConnected) { int n = f.Read(b, 0, b.Length); if (n == 0) { Thread.Sleep(5); continue; } lock (w) { w.Write((byte)1); w.Write(n); w.Write(b, 0, n); w.Flush(); } } } catch (Exception) { } }) { IsBackground = true }.Start();
    while (true) { var q = read.ReadString(); if (q == "v") { VerifyAsked = true; continue; }
      var a = Key(r, "t", q.Substring(1)); lock (w) { w.Write((byte)2); w.Write(a); w.Flush(); } } }
  // One number per key, the same one at each retry: the target applies it once.
  public static string Key(Remote r, string id, string text) { long seq = ++r.Seq; string a = ""; for (int i = 0; i < 30; i++) { a = r.TrySend(id, seq, text, 8000); if (a.StartsWith("ack")) return a + " (try " + (i + 1) + ")"; Thread.Sleep(300); } return a; }
}
public sealed class Front {
  readonly NamedPipeClientStream s; readonly BinaryWriter w; readonly AutoResetEvent answered = new(false); string answer; public long LastSeq, Received; public string Error;
  public Front(string pipe, string file, int waitMs) {
    s = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly); s.Connect(waitMs);
    var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read); f.Position = f.Length;
    w = new BinaryWriter(s, Encoding.UTF8, true); w.Write(f.Length); w.Flush(); var r = new BinaryReader(s, Encoding.UTF8, true); LastSeq = r.ReadInt64();
    new Thread(() => { try { while (true) { if (r.ReadByte() == 2) { answer = r.ReadString(); answered.Set(); continue; } var b = r.ReadBytes(r.ReadInt32()); f.Write(b, 0, b.Length); f.Flush(); Received += b.Length; } } catch (Exception e) { Error = e.GetType().Name; } }) { IsBackground = true }.Start(); }
  public string Key(string k) { w.Write("k" + k); w.Flush(); return answered.WaitOne(120000) ? answer : "no answer"; }
  public void Verify() { w.Write("v"); w.Flush(); }
}
