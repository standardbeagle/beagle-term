using System.Management.Automation;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.PtyHost;
using BeagleTerm.Pty.Transport;
using Porta.Pty;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// What makes a <see cref="PtyHostServer"/> a holder of remote terminals: they come from one
/// <see cref="RemoteTerminalConnection"/>, opened by the request <see cref="ConnectOp"/>.
///
/// <para>The password comes over the pipe, which only this user can open and which was made by this user, is kept in memory for
/// opening the session again, and is never logged, written or passed on to a program.</para>
/// </summary>
internal sealed class RemoteTerminalSource : ITerminalSource, IAsyncDisposable
{
    public const string ConnectOp = "connect";

    /// <summary>Listed in the welcome of a holder, so that nothing else is taken for one.</summary>
    public const string Feature = "remote-terminals";

    private readonly string _key;
    private readonly Action<string> _log;
    private readonly Func<PsRemoteTransportConfig, PSCredential?, bool, IRemoteTarget> _dial;
    private readonly object _lock = new();
    private RemoteTerminalConnection? _connection;

    /// <param name="key">The one connection it is for (<see cref="RemoteHolderKey"/>).</param>
    public RemoteTerminalSource(string key, Action<string> log, Func<PsRemoteTransportConfig, PSCredential?, bool, IRemoteTarget>? dial = null)
    {
        _key = key;
        _log = log;
        _dial = dial ?? ((config, credential, mayCompile) => new WsmanTarget(config, credential, mayCompile));
    }

    public int MaxTerminals => 16;

    public bool Busy { get { lock (_lock) return _connection?.Busy == true; } }

    public async Task<IPtyConnection> OpenAsync(PtyOptions options, CancellationToken ct)
    {
        RemoteTerminalConnection? connection;
        lock (_lock) connection = _connection;
        if (connection is null) throw new RemoteTerminalRefusedException("NotConnected", "The connection has not been opened.");
        return await connection.OpenAsync(CommandLine(options), string.IsNullOrEmpty(options.Cwd) ? null : options.Cwd,
            options.Cols, options.Rows, ct).ConfigureAwait(false);
    }

    public async Task<JsonObject?> AskAsync(string op, JsonObject message, CancellationToken ct)
    {
        if (op != ConnectOp) return null;
        try
        {
            var (config, credential) = Read(message);
            if (RemoteHolderKey.For(config, credential?.UserName) != _key)
                return Refusal("OtherConnection", "This holder serves another connection.");
            RemoteTerminalConnection connection;
            lock (_lock) connection = _connection ??= new RemoteTerminalConnection(config.HostLabel, _log);
            var mayCompile = message["mayCompile"]?.GetValue<bool>() == true;
            var info = await connection.ConnectAsync(() => _dial(config, credential, mayCompile), credential, ct).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["info"] = info.ToJson() };
        }
        catch (RemoteTerminalRefusedException ex) { return Refusal(ex.Reason, ex.Message); }
        catch (PsRemoteException ex)
        {
            _log($"connecting failed: {ex.Reason}: {ex.Detail}"); // its detail has the password taken out
            return Refusal(ex.Reason.ToString(), ex.Message);
        }
    }

    private static JsonObject Refusal(string reason, string message) => new() { ["ok"] = false, ["reason"] = reason, ["message"] = message };

    /// <summary>The request that opens the connection. <paramref name="credential"/> null: as the signed-in user.</summary>
    /// <param name="mayCompile">The user said yes, for this computer, to <see cref="RemoteTerminalRefusedException.CompileNotAgreed"/>.</param>
    public static JsonObject ConnectRequest(PsRemoteTransportConfig config, PSCredential? credential, bool mayCompile)
    {
        var request = new JsonObject { ["op"] = ConnectOp, ["uri"] = (config with { SessionInstanceId = null }).Uri, ["mayCompile"] = mayCompile };
        if (credential is null) return request;
        request["user"] = credential.UserName;
        request["password"] = credential.GetNetworkCredential().Password;
        return request;
    }

    private static (PsRemoteTransportConfig, PSCredential?) Read(JsonObject message)
    {
        var config = PsRemoteTransportConfig.ParseUri(message["uri"]?.GetValue<string>() ?? throw new InvalidDataException("connect without uri"));
        if (message["user"]?.GetValue<string>() is not { Length: > 0 } user) return (config, null);
        var password = new SecureString();
        foreach (var c in message["password"]?.GetValue<string>() ?? "") password.AppendChar(c);
        password.MakeReadOnly();
        return (config, new PSCredential(user, password));
    }

    /// <summary>One Windows command line, by the rules the C runtime takes it apart with.</summary>
    internal static string CommandLine(PtyOptions options)
    {
        if (options.VerbatimCommandLine) return string.Join(' ', options.CommandLine.Prepend(Quoted(options.App)));
        return string.Join(' ', options.CommandLine.Prepend(options.App).Select(Quoted));
    }

    private static string Quoted(string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\"") < 0) return argument;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { backslashes++; continue; }
            // Backslashes count double only in front of a quote.
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    public async ValueTask DisposeAsync()
    {
        RemoteTerminalConnection? connection;
        lock (_lock) (connection, _connection) = (_connection, null);
        if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
    }
}
