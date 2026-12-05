using System.Management.Automation.Runspaces;
using System.Reflection;

namespace BeagleTerm.PowerShell;

/// <summary>One secret this host's session server holds by lease (docs/design/secrets/SPEC.md §5.2).</summary>
/// <param name="Name">The secret's own name.</param>
/// <param name="Variables">
/// The variables it is set as on this host: its name and its aliases, as the session server decided
/// (a variable two held secrets would both set is in neither's list — never a pick).
/// </param>
/// <param name="Auto"><c>auto</c> delivery: every program the session starts gets it. Otherwise <c>on-request</c>.</param>
public sealed record HeldSessionSecret(string Name, IReadOnlyList<string> Variables, string Value, bool Auto);

/// <summary>
/// What a session runspace reads its secrets from. The session server owns the lease cache and installs
/// <see cref="Current"/>; a runspace outside one (the GUI, a test host) has none and holds nothing.
/// <c>Version</c> changes whenever the held set does, so a session re-reads it only then.
/// </summary>
public static class SessionSecretSource
{
    public static Func<(long Version, IReadOnlyList<HeldSessionSecret> Held)>? Current { get; set; }

    internal static (long Version, IReadOnlyList<HeldSessionSecret> Held) Read() =>
        Current?.Invoke() ?? (0, []);

    /// <summary>
    /// A held secret by its name, else by a variable it is set as (an alias); null when this host holds
    /// neither, or when the variable would name more than one.
    /// </summary>
    public static HeldSessionSecret? Find(string name)
    {
        var held = Read().Held;
        if (held.FirstOrDefault(s => s.Name == name) is { } byName) return byName;
        var byVariable = held.Where(s => s.Variables.Contains(name, SessionEnvironment.NameComparer)).Take(2).ToList();
        return byVariable.Count == 1 ? byVariable[0] : null;
    }
}

/// <summary>
/// ONE session runspace's secrets, as ps-bash holds them (<c>PsBash.Core.ShellSecrets</c>, ps-bash
/// <c>docs/specs/environment-model.md</c> §13; SPEC §5.4 here): <c>$KEY</c>, <c>$env:KEY</c> and
/// <c>printenv KEY</c> read the leased value in this session only, the programs it starts get the
/// <c>auto</c> ones (an <c>on-request</c> one only through <c>KEY=$secret:KEY cmd</c>), listings show
/// <see cref="Mask"/>, and nothing is ever written to the process environment every session shares.
/// </summary>
/// <remarks>
/// <para>
/// Bound at RUNTIME, by reflection on the type the runspace resolves: a ps-bash without
/// <c>ShellSecrets</c> (0.14.x) leaves <see cref="TryCreate"/> returning null, and the session then has
/// no shell-level secrets at all — <c>Get-BeagleSecret</c> and the <c>secret:</c> drive still work,
/// and nothing reaches a child. Failing closed is the point.
/// </para>
/// <para>
/// Registered with ps-bash only while it holds something: a registration, even an empty one, makes
/// ps-bash start every program of the session itself, which is not a change to make for a session
/// that has no secret to hand on.
/// </para>
/// </remarks>
internal sealed class SessionSecrets : IDisposable
{
    /// <summary>What a listing shows in place of a value — ps-bash's own <c>ShellSecrets.Mask</c>.</summary>
    public const string Mask = "‹secret›";

    private delegate bool TryGetFn(string name, out string value);

    private readonly Runspace _runspace;
    private readonly object _instance;
    private readonly Action<string, string, bool> _set;
    private readonly Func<string, bool> _remove;
    private readonly TryGetFn _tryGet;
    private readonly Func<string, string?, bool> _tryAssign;
    private readonly Func<IReadOnlyList<string>> _names;
    private readonly Action<object, object> _register;
    private readonly Action<object> _unregister;
    private readonly object _gate = new();
    private readonly HashSet<string> _given = new(SessionEnvironment.NameComparer);
    private long _version = -1;
    private bool _registered;
    private bool _disposed;

    private SessionSecrets(Runspace runspace, Type type, object instance)
    {
        _runspace = runspace;
        _instance = instance;
        const BindingFlags inst = BindingFlags.Public | BindingFlags.Instance;
        const BindingFlags stat = BindingFlags.Public | BindingFlags.Static;
        _set = (Action<string, string, bool>)type.GetMethod("Set", inst, [typeof(string), typeof(string), typeof(bool)])!
            .CreateDelegate(typeof(Action<string, string, bool>), instance);
        _remove = (Func<string, bool>)type.GetMethod("Remove", inst, [typeof(string)])!
            .CreateDelegate(typeof(Func<string, bool>), instance);
        _tryGet = (TryGetFn)type.GetMethod("TryGet", inst, [typeof(string), typeof(string).MakeByRefType()])!
            .CreateDelegate(typeof(TryGetFn), instance);
        _tryAssign = (Func<string, string?, bool>)type.GetMethod("TryAssign", inst, [typeof(string), typeof(string)])!
            .CreateDelegate(typeof(Func<string, string?, bool>), instance);
        var names = type.GetProperty("Names", inst)!.GetGetMethod()!;
        _names = () => (IReadOnlyList<string>)names.Invoke(instance, null)!;
        var register = type.GetMethod("Register", stat, [typeof(object), type])!;
        var unregister = type.GetMethod("Unregister", stat, [typeof(object)])!;
        _register = (rs, s) => register.Invoke(null, [rs, s]);
        _unregister = rs => unregister.Invoke(null, [rs]);
    }

    /// <summary>
    /// Secrets for <paramref name="runspace"/>, over <paramref name="shellSecretsType"/> (the
    /// <c>PsBash.Core.ShellSecrets</c> type the runspace resolves). Null when ps-bash has no such type or
    /// it lacks a member this needs.
    /// </summary>
    public static SessionSecrets? TryCreate(Runspace runspace, Type? shellSecretsType)
    {
        if (shellSecretsType is null) return null;
        try
        {
            var instance = Activator.CreateInstance(shellSecretsType)!;
            return new SessionSecrets(runspace, shellSecretsType, instance);
        }
        catch (Exception ex) when (ex is MissingMethodException or NullReferenceException or ArgumentException
                                       or TargetInvocationException or MemberAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether this session holds anything now.</summary>
    public bool Any
    {
        get { lock (_gate) return _registered; }
    }

    /// <summary>
    /// Brings the session up to what the host holds: a rotation replaces the value (the host's set
    /// wins over a script's own assignment), a revocation or expiry takes the name away. A no-op when
    /// nothing changed since the last call. Called before each command.
    /// </summary>
    public void Sync()
    {
        var (version, held) = SessionSecretSource.Read();
        lock (_gate)
        {
            if (_disposed || version == _version) return;
            _version = version;
            var now = new HashSet<string>(SessionEnvironment.NameComparer);
            foreach (var secret in held)
                foreach (var variable in secret.Variables)
                {
                    // The server already left out contested variables; a twin that differs only in
                    // case (Windows) is set by neither rather than by whichever came first.
                    if (!now.Add(variable)) { _remove(variable); continue; }
                    _set(variable, secret.Value, secret.Auto);
                }
            foreach (var gone in _given.Where(n => !now.Contains(n)).ToList())
                _remove(gone);
            // A name a script assigned to (TryAssign keeps it) but the host no longer holds is dropped too.
            foreach (var stray in _names().Where(n => !now.Contains(n)).ToList())
                _remove(stray);
            _given.Clear();
            _given.UnionWith(now);

            if (now.Count > 0 && !_registered) { _register(_runspace, _instance); _registered = true; }
            else if (now.Count == 0 && _registered) { _unregister(_runspace); _registered = false; }
        }
    }

    /// <summary>The session's value of <paramref name="name"/>, for the <c>Env:</c> drive's reads.</summary>
    public bool TryGet(string name, out string value)
    {
        lock (_gate)
        {
            if (_registered) return _tryGet(name, out value);
        }
        value = "";
        return false;
    }

    /// <summary>
    /// A script's own write to <paramref name="name"/>: when the session holds it, it stays here (null
    /// drops it) and true is returned; otherwise false, and the write goes to the session environment.
    /// </summary>
    public bool TryAssign(string name, string? value)
    {
        lock (_gate)
        {
            return _registered && _tryAssign(name, value);
        }
    }

    /// <summary>The variable names the session holds now.</summary>
    public IReadOnlyList<string> Names
    {
        get { lock (_gate) return _registered ? _names() : []; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_registered)
            {
                try { _unregister(_runspace); } catch (TargetInvocationException) { }
                _registered = false;
            }
        }
    }
}
