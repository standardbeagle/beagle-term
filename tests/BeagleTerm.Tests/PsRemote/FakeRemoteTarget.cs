using System.Management.Automation;
using System.Text;
using BeagleTerm.SessionServer.RemoteTerminals;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// Another computer with one session: its terminals write what a test says (<see cref="Write"/>) and keep what is typed. By the
/// rules of <c>Target/RemoteTerminal.cs</c>: offsets, numbers, the same id is the same terminal.
/// </summary>
internal sealed class FakeRemoteTarget : IRemoteTarget
{
    internal sealed class Terminal
    {
        public required string CommandLine;
        public readonly StringBuilder Output = new();
        public readonly StringBuilder Typed = new();
        public readonly List<(int Cols, int Rows)> Sizes = [];
        public int KeptFrom;
        public int Sent;
        public long LastInput;
        public int? ExitCode;
    }

    private readonly object _lock = new();
    public readonly Dictionary<string, Terminal> Terminals = [];
    public readonly List<string> Ended = [];
    public int Starts;
    public int Opened;
    public bool Disposed;

    /// <summary>The next request with this name is carried out, and its answer is lost.</summary>
    public string? LoseAnswerOf;
    /// <summary>Requests with this name do not come back until it completes.</summary>
    public (string Name, Task Until)? Hold;
    /// <summary>The connection has broken: nothing arrives, no request can be made.</summary>
    public bool Broken;
    /// <summary>What <see cref="ReattachAsync"/> finds: true the session, false none, null no answer.</summary>
    public bool? Found = true;
    public Exception? RefuseOpen;
    public Exception? RefuseStart;
    /// <summary>Set: the password in use is refused, until another one comes.</summary>
    public Exception? RefuseSignIn;
    public int Reattached;
    public string? Password;

    public Action<string, string>? Output { private get; set; }
    public bool IsOpen => !Broken;

    public Terminal Only { get { lock (_lock) return Terminals.Values.Single(); } }
    /// <summary>The terminals there are now; a server that shuts down may forget one meanwhile.</summary>
    public string[] Ids { get { lock (_lock) return [.. Terminals.Keys]; } }

    public Task<RemoteTargetInfo> OpenAsync(CancellationToken ct)
    {
        Opened++;
        return RefuseOpen is { } no ? Task.FromException<RemoteTargetInfo>(no) : Task.FromResult(new RemoteTargetInfo("5.1", 26100, 7200));
    }

    public bool SignInWith(PSCredential? credential)
    {
        var given = credential?.GetNetworkCredential().Password;
        if (given == Password) return false;
        (Password, RefuseSignIn) = (given, null);
        return true;
    }

    public Task<bool> ReattachAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Reattached);
        if (RefuseSignIn is { } no) return Task.FromException<bool>(no);
        if (Found is not { } found) return Task.FromException<bool>(new IOException("no answer"));
        if (found) Broken = false;
        return Task.FromResult(found);
    }

    private async Task<T> RequestAsync<T>(string name, Func<T> what)
    {
        if (Hold is { } hold && hold.Name == name) await hold.Until;
        if (Broken) throw new IOException("broken");
        T answer;
        lock (_lock) answer = what();
        if (LoseAnswerOf != name) return answer;
        LoseAnswerOf = null;
        throw new IOException("the answer was lost");
    }

    public Task<int> StartAsync(string id, string commandLine, string? folder, int cols, int rows, CancellationToken ct) => RequestAsync("start", () =>
    {
        if (RefuseStart is { } no) throw no;
        if (Terminals.TryAdd(id, new Terminal { CommandLine = commandLine })) Starts++;
        return 4711;
    });

    public Task<bool> SendFromAsync(string id, long offset, long taken, CancellationToken ct) => RequestAsync("send", () =>
    {
        if (!Terminals.TryGetValue(id, out var t)) return false;
        t.Sent = (int)offset;
        SendLocked(id, t);
        return true;
    });

    public Task<long> InputAsync(string id, long number, byte[] data, CancellationToken ct) => RequestAsync("input", () =>
    {
        if (!Terminals.TryGetValue(id, out var t)) return -1L;
        if (number <= t.LastInput) return t.LastInput;
        t.Typed.Append(Encoding.UTF8.GetString(data));
        return t.LastInput = number;
    });

    public Task<IReadOnlyList<string>> HeardAsync(IReadOnlyList<(string Id, long Taken)> terminals, CancellationToken ct) =>
        RequestAsync<IReadOnlyList<string>>("heard", () => terminals.Select(t => t.Id).Where(id => !Terminals.ContainsKey(id)).ToList());

    public Task ResizeAsync(string id, int cols, int rows, CancellationToken ct) => RequestAsync("resize", () =>
    {
        if (Terminals.TryGetValue(id, out var t)) t.Sizes.Add((cols, rows));
        return true;
    });

    public Task KillAsync(string id, CancellationToken ct) => RequestAsync("kill", () => { ExitLocked(id, 1); return true; });

    public Task ForgetAsync(string id, CancellationToken ct) => RequestAsync("forget", () =>
    {
        if (Terminals.Remove(id)) Ended.Add(id);
        return true;
    });

    /// <summary>The program writes. Nothing of it arrives while the connection is broken.</summary>
    public void Write(string text, bool lostOnTheWay = false)
    {
        lock (_lock)
        {
            var (id, t) = Terminals.Single();
            t.Output.Append(text);
            if (lostOnTheWay) t.Sent = t.Output.Length;
            else SendLocked(id, t);
        }
    }

    public void Exit(int code)
    {
        lock (_lock) ExitLocked(Terminals.Single().Key, code);
    }

    private void ExitLocked(string id, int code)
    {
        if (!Terminals.TryGetValue(id, out var t)) return;
        t.ExitCode ??= code;
        SendLocked(id, t);
    }

    private void SendLocked(string id, Terminal t)
    {
        if (Broken) return;
        if (t.Sent < t.KeptFrom)
        {
            Output?.Invoke(id, $"gap {t.KeptFrom}");
            t.Sent = t.KeptFrom;
        }
        if (t.Sent < t.Output.Length)
        {
            Output?.Invoke(id, $"{t.Sent} {Convert.ToBase64String(Encoding.UTF8.GetBytes(t.Output.ToString(t.Sent, t.Output.Length - t.Sent)))}");
            t.Sent = t.Output.Length;
        }
        if (t.ExitCode is { } code) Output?.Invoke(id, $"exit {code} {t.Output.Length}");
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
