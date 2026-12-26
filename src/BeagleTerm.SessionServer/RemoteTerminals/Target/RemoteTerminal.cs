// BeagleTerm: a terminal on this computer for a user who is signed in to it over PowerShell remoting.
// Sent as text over that session and compiled in it by Add-Type; nothing is installed, and it ends with the session.
// C# 5 only: Windows PowerShell 5.1 compiles it with the .NET Framework's compiler.
//
// The table below belongs to the remoting process, not to a command in it: a command that is lost ends no program.
// Output has absolute offsets, so a reader that names the next byte it wants loses and repeats nothing that is still kept.
// Input has numbers: one that is sent again after a silence is taken once.
// Output is sent only to a reader that has been heard from lately: WinRM ends a session in which a message waits for minutes.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public sealed class BeagleRemoteTerminal1
{
    const int RingBytes = 8 * 1024 * 1024;   // kept while the connection is silent
    const int Window = 256 * 1024;           // sent ahead of what the reader has taken
    const int Record = 32 * 1024;
    const int LeaseMs = 10000;               // how long a reader counts as there after it was last heard from; the program waits as long
    const int MaxInput = 1024 * 1024;        // typed and not yet taken by the program

    static readonly Dictionary<string, BeagleRemoteTerminal1> Table = new Dictionary<string, BeagleRemoteTerminal1>();

    readonly object gate = new object();
    readonly byte[] ring = new byte[RingBytes];
    readonly Queue<byte[]> input = new Queue<byte[]>();
    IntPtr console, process, job;
    FileStream keys, screen;
    long start, end, acked, lastInput;
    int inputBytes, heardAt, epoch, code, pid;
    bool heard, exited, drained, closed;

    static BeagleRemoteTerminal1 Find(string id)
    {
        lock (Table) { BeagleRemoteTerminal1 t; return Table.TryGetValue(id, out t) ? t : null; }
    }

    // The same id again is the same terminal: a request whose answer was lost starts nothing twice.
    public static int Start(string id, string commandLine, string folder, int cols, int rows)
    {
        lock (Table)
        {
            BeagleRemoteTerminal1 t;
            if (Table.TryGetValue(id, out t)) return t.pid;
            t = new BeagleRemoteTerminal1();
            t.Open(commandLine, folder, cols, rows);
            Table.Add(id, t);
            return t.pid;
        }
    }

    // The number of the last input taken; the caller sends one that was not taken again. -1: there is no such terminal.
    public static long Input(string id, long number, string base64)
    {
        BeagleRemoteTerminal1 t = Find(id);
        if (t == null) return -1;
        byte[] bytes = Convert.FromBase64String(base64);
        lock (t.gate)
        {
            if (number <= t.lastInput) return t.lastInput;
            if (t.exited) { t.lastInput = number; return number; }
            if (t.inputBytes > 0 && t.inputBytes + bytes.Length > MaxInput) return t.lastInput;
            t.input.Enqueue(bytes); t.inputBytes = t.inputBytes + bytes.Length; t.lastInput = number;
            Monitor.PulseAll(t.gate);
            return number;
        }
    }

    public static void Resize(string id, int cols, int rows)
    {
        BeagleRemoteTerminal1 t = Find(id);
        if (t == null) return;
        lock (t.gate) { if (!t.closed) ResizePseudoConsole(t.console, Pack(cols, rows)); }
    }

    // Ends the program and everything it started. Its last output and its end are still told.
    public static void Kill(string id)
    {
        BeagleRemoteTerminal1 t = Find(id);
        if (t == null) return;
        lock (t.gate) t.End();
    }

    public static void Forget(string id)
    {
        BeagleRemoteTerminal1 t;
        lock (Table) { if (!Table.TryGetValue(id, out t)) return; Table.Remove(id); }
        lock (t.gate) { t.epoch++; t.End(); Monitor.PulseAll(t.gate); }
    }

    // "id:taken-up-to" each. Says that the reader is there, and gives back the ids that are not known here.
    public static string Heard(string terminals)
    {
        StringBuilder unknown = new StringBuilder();
        foreach (string one in terminals.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = one.IndexOf(':');
            BeagleRemoteTerminal1 t = Find(one.Substring(0, colon));
            if (t == null) { unknown.Append(one.Substring(0, colon)).Append(' '); continue; }
            lock (t.gate) t.Hear(long.Parse(one.Substring(colon + 1)));
        }
        return unknown.ToString().Trim();
    }

    // Sends the output from an offset on, as events of the session: they go out at once, where a command's output waits half a second.
    // A later call ends the one before it.
    public static bool Send(string id, long from, long taken, Action<string, string> events)
    {
        BeagleRemoteTerminal1 t = Find(id);
        if (t == null) return false;
        int mine;
        lock (t.gate) { mine = ++t.epoch; t.acked = taken; t.Hear(taken); }
        Spawn(delegate { t.SendLoop(id, from, mine, events); });
        return true;
    }

    void Hear(long upTo)
    {
        heard = true; heardAt = Environment.TickCount;
        if (upTo > acked) acked = upTo;
        Monitor.PulseAll(gate);
    }

    bool HeardWithin(int ms) { return heard && unchecked(Environment.TickCount - heardAt) < ms; }

    void SendLoop(string id, long at, int mine, Action<string, string> events)
    {
        try
        {
            while (true)
            {
                string record;
                lock (gate)
                {
                    if (epoch != mine) return;
                    bool over = exited && drained && at >= end;
                    if (!HeardWithin(LeaseMs) || at - acked >= Window || (at >= end && !over)) { Monitor.Wait(gate, 1000); continue; }
                    // What is gone counts as taken: nobody will ever say so, and the sending would wait for it.
                    if (at < start) { record = "gap " + start; at = start; if (acked < start) acked = start; }
                    else if (over) record = "exit " + code + " " + end;
                    else
                    {
                        int n = (int)Math.Min(Record, end - at); byte[] piece = new byte[n];
                        Copy(at, piece, n); record = at + " " + Convert.ToBase64String(piece); at += n;
                    }
                }
                events(id, record);
                if (record[0] == 'e') return;
            }
        }
        catch (Exception) { }   // the session is going; whoever comes next asks again from where it stands
    }

    void Copy(long from, byte[] to, int n)
    {
        for (int i = 0; i < n; )
        {
            int p = (int)((from + i) % RingBytes); int c = Math.Min(n - i, RingBytes - p);
            Buffer.BlockCopy(ring, p, to, i, c); i += c;
        }
    }

    void ReadLoop()
    {
        byte[] buffer = new byte[65536];
        try
        {
            while (true)
            {
                int n = screen.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                lock (gate)
                {
                    // The program waits for a reader that is there, and never for one that is gone.
                    while (!exited && !closed && HeardWithin(LeaseMs) && end + n - acked > RingBytes) Monitor.Wait(gate, 250);
                    for (int i = 0; i < n; )
                    {
                        int p = (int)((end + i) % RingBytes); int c = Math.Min(n - i, RingBytes - p);
                        Buffer.BlockCopy(buffer, i, ring, p, c); i += c;
                    }
                    end += n; if (end - start > RingBytes) start = end - RingBytes;
                    Monitor.PulseAll(gate);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        lock (gate) { drained = true; Monitor.PulseAll(gate); }
    }

    // Its own thread: a program that does not read its input must not hold up the session's one command at a time.
    void KeyLoop()
    {
        try
        {
            while (true)
            {
                byte[] next;
                lock (gate)
                {
                    while (input.Count == 0 && !exited) Monitor.Wait(gate);
                    if (exited) return;
                    next = input.Peek();
                }
                keys.Write(next, 0, next.Length); keys.Flush();
                lock (gate) { input.Dequeue(); inputBytes -= next.Length; }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    void WaitLoop()
    {
        WaitForSingleObject(process, 0xFFFFFFFF);
        int c; GetExitCodeProcess(process, out c);
        Thread.Sleep(100);
        IntPtr pc;
        lock (gate) { closed = true; pc = console; Monitor.PulseAll(gate); }
        ClosePseudoConsole(pc);              // sends the last of the screen; the output then ends
        lock (gate)
        {
            code = c; exited = true;
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            CloseHandle(process); process = IntPtr.Zero;
            Monitor.PulseAll(gate);
        }
        try { keys.Dispose(); } catch (IOException) { }
    }

    void End()
    {
        if (process == IntPtr.Zero) return;
        if (job != IntPtr.Zero) TerminateJobObject(job, 1);
        TerminateProcess(process, 1);
    }

    static void Spawn(ThreadStart what) { Thread t = new Thread(what); t.IsBackground = true; t.Start(); }

    void Open(string commandLine, string folder, int cols, int rows)
    {
        SafeFileHandle inRead, inWrite, outRead, outWrite;
        Check(CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0));
        Check(CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0));
        int hr = CreatePseudoConsole(Pack(cols, rows), inRead, outWrite, 0, out console);
        inRead.Dispose(); outWrite.Dispose();
        if (hr != 0) { inWrite.Dispose(); outRead.Dispose(); Marshal.ThrowExceptionForHR(hr); }
        PROCESS_INFORMATION info = new PROCESS_INFORMATION();
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        IntPtr list = Marshal.AllocHGlobal(size);
        bool made = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, 1, 0, ref size)); made = true;
            Check(UpdateProcThreadAttribute(list, 0, (IntPtr)0x20016, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            STARTUPINFOEX si = new STARTUPINFOEX();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFOEX)); si.attributes = list;
            si.flags = 0x100;                // its own console, never the remoting process's pipes
            Check(CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                0x80000 | 0x400 | 0x4, IntPtr.Zero, string.IsNullOrEmpty(folder) ? null : folder, ref si, out info));
        }
        catch
        {
            // Nothing reads the output yet, and closing the console may wait for exactly that.
            outRead.Dispose(); inWrite.Dispose(); ClosePseudoConsole(console);
            throw;
        }
        finally
        {
            if (made) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
        }
        process = info.process; pid = info.pid;
        // What it starts ends with it. Where Windows refuses that, only the program itself does.
        job = CreateJobObjectW(IntPtr.Zero, null);
        if (job != IntPtr.Zero)
        {
            JOB_LIMITS limits = new JOB_LIMITS(); limits.flags = 0x2000;
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JOB_LIMITS))) || !AssignProcessToJobObject(job, process))
            { CloseHandle(job); job = IntPtr.Zero; }
        }
        ResumeThread(info.thread); CloseHandle(info.thread);
        keys = new FileStream(inWrite, FileAccess.Write, 1); screen = new FileStream(outRead, FileAccess.Read, 1);
        Spawn(ReadLoop); Spawn(KeyLoop); Spawn(WaitLoop);
    }

    static int Pack(int cols, int rows) { return (rows << 16) | (cols & 0xFFFF); }
    static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOEX
    {
        public int cb; public IntPtr reserved, desktop, title; public int x, y, cx, cy, ccx, ccy, fill, flags;
        public short show, reserved2; public IntPtr reserved3, stdin, stdout, stderr; public IntPtr attributes;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr process, thread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOB_LIMITS
    {
        public long time1, time2; public uint flags; public UIntPtr min, max; public uint active; public UIntPtr affinity;
        public uint priority, scheduling; public ulong io1, io2, io3, io4, io5, io6; public UIntPtr m1, m2, m3, m4;
    }
    [DllImport("kernel32", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr security, int size);
    [DllImport("kernel32")] static extern int CreatePseudoConsole(int size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32")] static extern int ResizePseudoConsole(IntPtr console, int size);
    [DllImport("kernel32")] static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessW(string app, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr environment, string folder, ref STARTUPINFOEX si, out PROCESS_INFORMATION info);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr handle, out int code);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr handle, int code);
    [DllImport("kernel32")] static extern bool TerminateJobObject(IntPtr handle, int code);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")] static extern uint ResumeThread(IntPtr handle);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr security, string name);
    [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int what, ref JOB_LIMITS limits, int size);
    [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
