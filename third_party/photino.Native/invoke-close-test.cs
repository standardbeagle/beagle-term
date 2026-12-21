#:package Photino.NET@4.0.16
#:property TargetFramework=net10.0
#:property RestorePackagesWithLockFile=false
#:property PublishAot=false
#:property AllowUnsafeBlocks=true

// Closes a Photino window while other threads are still sending work to it, over and over, each time in a process of
// its own: Photino.Native 4.0.22 can crash there (README.md, "The crash at Invoke").
//
//   dotnet run third_party/photino.Native/invoke-close-test.cs -- [<Photino.Native.dll>] [rounds] [seconds a round] [hold]
//
// The fault needs a thread to lose the processor between two instructions, which millions of calls may not show. So
// each thread is held for about `hold` microseconds (200; 0 for none) at the two places where Windows may pause it
// anyway: a sender before it takes Invoke's lock, and the window's thread after it has released it. The DLL runs as it
// is; only its imports of the two lock functions go through this test.
//
// Windows only, with the WebView2 runtime. Without a path it tests win-x64/Photino.Native.dll beside this file.
// Exit 0: every window closed cleanly. Exit 1: a round crashed or hung. Exit 2: no
// window could be opened here, so nothing was tested.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Photino.NET;

if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Windows only"); return 2; }
return args is ["--round", var library, var length, var hold] ? Round.Run(library, double.Parse(length), int.Parse(hold)) : Parent(args);

static int Parent(string[] args)
{
    var dll = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(Here(), "win-x64", "Photino.Native.dll"));
    var rounds = args.Length > 1 ? int.Parse(args[1]) : 20;
    var seconds = args.Length > 2 ? args[2] : "1";
    var hold = args.Length > 3 ? args[3] : "200";
    Console.WriteLine($"{dll}\nSHA256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll)))}");
    var bad = 0;
    for (var i = 1; i <= rounds; i++)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "--round", dll, seconds, hold }) start.ArgumentList.Add(a);
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        var ended = child.WaitForExit(TimeSpan.FromSeconds(double.Parse(seconds) + 60));
        if (!ended) { child.Kill(true); child.WaitForExit(); }
        var verdict = !ended ? "HUNG" : child.ExitCode == 0 ? "closed" : $"CRASHED 0x{child.ExitCode:X8}";
        if (ended && child.ExitCode == unchecked((int)0xE0434352)) // a .NET exception: the test's own trouble, not the fault
        {
            Console.Error.WriteLine($"round {i}: the window could not run here (WebView2 runtime?): {error.Result.Trim()}");
            return 2;
        }
        if (verdict != "closed") bad++;
        Console.WriteLine($"round {i}: {verdict} {output.Result.Split('\n').FirstOrDefault(l => l.Contains("calls"))?.Trim()}");
        if (verdict != "closed" && bad == 1) Console.WriteLine(error.Result.Trim());
    }
    Console.WriteLine($"{rounds - bad} of {rounds} rounds closed cleanly, {bad} did not");
    return bad == 0 ? 0 : 1;
}

static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static unsafe class Round
{
    private static long _sent;

    public static int Run(string library, double seconds, int hold)
    {
        SetErrorMode(0x8003); // no crash dialog and no report: the exit code says it
        NativeLibrary.SetDllImportResolver(typeof(PhotinoWindow).Assembly, (name, _, _) =>
            name.StartsWith("Photino.Native", StringComparison.OrdinalIgnoreCase) ? Loaded(library, hold) : 0);
        var done = 0;
        var main = new Thread(() =>
        {
            _windowThread = GetCurrentThreadId();
            var window = new PhotinoWindow().SetLogVerbosity(0).SetTitle("invoke-close-test").SetSize(300, 200)
                .LoadRawString("<p>invoke-close-test</p>");
            window.WindowCreated += (_, _) =>
            {
                for (var i = 0; i < 8; i++) new Thread(() => Send(window)) { IsBackground = true }.Start();
                new Thread(() => { Thread.Sleep(TimeSpan.FromSeconds(seconds)); window.Close(); }) { IsBackground = true }.Start();
            };
            window.WaitForClose();
            done = 1;
        });
#pragma warning disable CA1416 // Windows only: checked at the top
        main.SetApartmentState(ApartmentState.STA);
#pragma warning restore CA1416
        main.Start();
        main.Join();
        Console.WriteLine($"{Interlocked.Read(ref _sent)} calls");
        Console.Out.Flush();
        Environment.Exit(done == 1 ? 0 : 3);
        return 0;
    }

    // ---- holding a thread at the lock ----

    private static uint _windowThread;
    private static long _hold;
    private static delegate* unmanaged<nint, void> _acquire, _release;

    private static nint Loaded(string library, int hold)
    {
        var module = NativeLibrary.Load(library);
        if (hold == 0 || _hold != 0) return module;
        _hold = hold * Stopwatch.Frequency / 1_000_000;
        _acquire = (delegate* unmanaged<nint, void>)Redirect(module, "AcquireSRWLockExclusive", (nint)(delegate* unmanaged<nint, void>)&Acquire);
        _release = (delegate* unmanaged<nint, void>)Redirect(module, "ReleaseSRWLockExclusive", (nint)(delegate* unmanaged<nint, void>)&Release);
        return module;
    }

    [UnmanagedCallersOnly]
    private static void Acquire(nint srwLock)
    {
        if (GetCurrentThreadId() != _windowThread) Hold(Random.Shared.NextInt64(4 * _hold)); // the window has the other senders to serve first
        _acquire(srwLock);
    }

    [UnmanagedCallersOnly]
    private static void Release(nint srwLock)
    {
        _release(srwLock);
        if (GetCurrentThreadId() == _windowThread) Hold(_hold);
    }

    private static void Hold(long ticks)
    {
        for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetTimestamp() - start < ticks;) Thread.SpinWait(10);
    }

    /// <summary>Points the module's import of a KERNEL32 function at another one; the function it pointed at.</summary>
    private static nint Redirect(nint module, string function, nint to)
    {
        var image = (byte*)module;
        var directory = image + *(int*)(image + 0x3C) + 24 + 112 + 8;
        for (var entry = (int*)(image + *(int*)directory); entry[3] != 0; entry += 5)
        {
            var names = (long*)(image + entry[0]);
            var slots = (nint*)(image + entry[4]);
            for (var i = 0; names[i] != 0; i++)
            {
                if (names[i] < 0 || Marshal.PtrToStringAnsi((nint)(image + names[i] + 2)) != function) continue;
                var was = slots[i];
                if (!VirtualProtect((nint)(slots + i), sizeof(nint), 4, out var protection)) throw new System.ComponentModel.Win32Exception();
                slots[i] = to;
                VirtualProtect((nint)(slots + i), sizeof(nint), protection, out _);
                return was;
            }
        }
        throw new InvalidOperationException($"the DLL does not import {function}: hold its threads some other way");
    }

    private static void Send(PhotinoWindow window)
    {
        while (true)
        {
            window.Invoke(static () => { });
            Interlocked.Increment(ref _sent);
            ReuseTheStack();
        }
    }

    /// <summary>What any caller does next: it writes over the frame Invoke has just left.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReuseTheStack()
    {
        Span<byte> frame = stackalloc byte[4096];
        frame.Fill(0x23);
        GC.KeepAlive(frame[^1]);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll"), SuppressGCTransition]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(nint address, nint size, uint protection, out uint previous);
}
