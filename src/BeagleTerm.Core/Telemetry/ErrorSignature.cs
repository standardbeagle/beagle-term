using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Telemetry;

/// <summary>
/// What an exception is allowed to contribute to usage statistics: its type, and the names of the
/// first few methods of OUR code it passed through. Nothing else — not the message (which quotes
/// paths, hosts, commands and server replies), not file names or line numbers, not arguments, not
/// the frames of other people's code.
///
/// <para>
/// Every part is read from metadata (<see cref="MethodBase"/>, <see cref="Type"/>), never from
/// <see cref="Exception.Message"/> or <see cref="Exception.StackTrace"/> text, and then held to the
/// schema's identifier patterns: an identifier cannot hold a slash, a colon, a space, an at-sign or a
/// hyphen, so whatever a type or method is called it cannot carry a path, a URL or a host name.
/// </para>
/// </summary>
public sealed record ErrorSignature(string Process, string Type, IReadOnlyList<string> Frames)
{
    public const string Gui = "gui";
    public const string Daemon = "daemon";

    /// <summary>Frames kept: enough to tell two failures apart, too few to describe a session.</summary>
    public const int MaxFrames = 4;

    private static readonly string[] KnownTypeRoots = ["System", "Microsoft", "BeagleTerm", "PsBash", "Tmds", "Velopack", "Photino"];
    private static readonly string[] OwnRoots = ["BeagleTerm", "PsBash"];
    private static readonly Regex Segment = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>A stable key: two signatures with the same key are the same failure.</summary>
    public string Key => Process + "|" + Type + "|" + string.Join(">", Frames);

    public static ErrorSignature From(Exception ex, string process)
    {
        ArgumentNullException.ThrowIfNull(ex);
        // An aggregate or a target-invocation wrapper says nothing; the failure is the first inner one.
        var e = ex;
        for (var depth = 0; depth < 4 && e is AggregateException { InnerExceptions.Count: > 0 } or TargetInvocationException { InnerException: not null }; depth++)
            e = e is AggregateException agg ? agg.InnerExceptions[0] : e.InnerException!;

        var frames = new List<string>(MaxFrames);
        try
        {
            foreach (var frame in new StackTrace(e, fNeedFileInfo: false).GetFrames())
            {
                if (frames.Count >= MaxFrames) break;
                if (FrameName(frame.GetMethod()) is { } name && (frames.Count == 0 || frames[^1] != name))
                    frames.Add(name);
            }
        }
        catch
        {
            // A stack that cannot be walked still has a type.
        }
        return new ErrorSignature(process == Daemon ? Daemon : Gui, TypeName(e.GetType()), frames);
    }

    /// <summary>The exception's full type name when it is from a known namespace, else <c>Other</c>.</summary>
    public static string TypeName(Type type)
    {
        var name = Identifier(type);
        if (name is null) return "Other";
        var root = name.Split('.')[0];
        return KnownTypeRoots.Contains(root, StringComparer.Ordinal) ? name : "Other";
    }

    /// <summary>
    /// <c>Namespace.Type.Method</c> for a method of our own code, else null. Compiler-generated
    /// shapes are folded back to the method a person wrote: an async or iterator state machine
    /// (<c>&lt;ConnectAsync&gt;d__12.MoveNext</c>) and a lambda's closure
    /// (<c>&lt;&gt;c__DisplayClass4_0.&lt;Run&gt;b__0</c>) both name the method they came from.
    /// </summary>
    public static string? FrameName(MethodBase? method)
    {
        if (method?.DeclaringType is not { } declaring) return null;
        var methodName = method.Name;
        var type = declaring;
        // Walk out of compiler-generated nested types, remembering the user method they stand for.
        for (var hops = 0; hops < 4 && type.Name.StartsWith('<') && type.DeclaringType is { } outer; hops++)
        {
            if (Between(type.Name, '<', '>') is { Length: > 0 } inner) methodName = inner;
            type = outer;
        }
        if (methodName.StartsWith('<') && Between(methodName, '<', '>') is { Length: > 0 } lambdaOwner) methodName = lambdaOwner;
        if (methodName is ".ctor" or ".cctor") methodName = methodName == ".ctor" ? "ctor" : "cctor";

        var typeName = Identifier(type);
        if (typeName is null || !Segment.IsMatch(methodName)) return null;
        if (!OwnRoots.Contains(typeName.Split('.')[0], StringComparer.Ordinal)) return null;
        var full = typeName + "." + methodName;
        return full.Length <= 200 ? full : null;
    }

    private static string? Between(string s, char open, char close)
    {
        var a = s.IndexOf(open);
        var b = s.IndexOf(close, a + 1);
        return a >= 0 && b > a ? s[(a + 1)..b] : null;
    }

    /// <summary>A type's name as dot-separated identifier segments (nesting and generic arity folded), or null.</summary>
    private static string? Identifier(Type type)
    {
        var raw = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName;
        if (string.IsNullOrEmpty(raw)) return null;
        var sb = new StringBuilder();
        var segments = 0;
        foreach (var part in raw.Replace('+', '.').Split('.'))
        {
            var p = part;
            var tick = p.IndexOf('`');
            if (tick >= 0) p = p[..tick];
            if (!Segment.IsMatch(p)) return null;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(p);
            if (++segments > 11) return null;
        }
        return sb.Length is > 0 and <= 160 ? sb.ToString() : null;
    }
}
