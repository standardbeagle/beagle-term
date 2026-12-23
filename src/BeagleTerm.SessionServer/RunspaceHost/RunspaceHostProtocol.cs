using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// The wire between a session server and one of its runspace hosts (docs/design/live-upgrade.md §11.3).
/// The PTY host's framing (<see cref="BeagleTerm.PtyHost.Protocol.PtyHostFrames"/>), control frames
/// only, and the PTY host's versioning rules: a daemon drives any host whose protocol is in
/// [<see cref="MinVersion"/>, <see cref="Version"/>]; within a version a change is additive (a new call
/// or field, used only when the host lists its feature in <c>welcome</c>); an incompatible change is a
/// new version and a new pipe-name prefix (<see cref="PipeName"/>).
///
/// <para>A runspace host outlives the daemon that started it (that is its point), so the daemon that
/// talks to it may be several builds newer: never repurpose a field, never drop one a supported host
/// sends, and raise <see cref="MinVersion"/> only once no host can still speak the old one.</para>
/// </summary>
internal static class RunspaceHostProtocol
{
    /// <summary>The protocol this build's host speaks.</summary>
    public const int Version = 1;

    /// <summary>The oldest host protocol this build's daemon can drive.</summary>
    public const int MinVersion = 1;

    /// <summary>The mode argument that makes the session server a runspace host.</summary>
    public const string Mode = "--ps-host";

    /// <summary>A frame larger than this is a broken peer (the PTY host's limit).</summary>
    public const int MaxFrameBytes = BeagleTerm.PtyHost.Protocol.PtyHostProtocol.MaxFrameBytes;

    /// <summary>
    /// The largest reply a host sends, in <see cref="Ops.ReplyPart"/> frames when it is over one frame: the
    /// daemon's own client frame bound (<see cref="ServerClient.MaxFrameChars"/>), so a hosted session can
    /// answer whatever the daemon could pass on. Past it the call is answered <see cref="Errors.TooLarge"/>.
    /// </summary>
    public const int MaxReplyBytes = ServerClient.MaxFrameChars;

    /// <summary>The reply bytes one <see cref="Ops.ReplyPart"/> carries (base64: a third more, well inside a frame).</summary>
    public const int ReplyPartBytes = 4 * 1024 * 1024;

    /// <summary>What a daemon can take, sent in <c>hello {accepts}</c>; a host uses one only when it is listed.</summary>
    public static class Accepts
    {
        /// <summary>A reply over one frame comes as <see cref="Ops.ReplyPart"/> frames.</summary>
        public const string ReplyParts = "reply-parts";

        public static readonly string[] All = [ReplyParts];
    }

    /// <summary>What a version-1 host can do beyond the core calls.</summary>
    public static class Features
    {
        /// <summary>The execution stream resumes from a <c>seq</c> (<c>hello {from}</c>).</summary>
        public const string Resume = "resume";
        /// <summary>The X-ray grid and Strata calls (<c>grid.*</c>).</summary>
        public const string Grids = "grids";
        /// <summary>Parameter forms (<c>form.*</c>).</summary>
        public const string Forms = "forms";
        /// <summary>Background jobs (<c>jobs.*</c>, <c>job</c> events).</summary>
        public const string Jobs = "jobs";

        public static readonly string[] All = [Resume, Grids, Forms, Jobs];
    }

    /// <summary>The ops of a control frame.</summary>
    public static class Ops
    {
        public const string Hello = "hello";
        public const string Welcome = "welcome";
        public const string Call = "call";
        public const string Reply = "reply";
        /// <summary>One slice of a reply too large for a frame: <c>{id, data (base64), last}</c>, in order.</summary>
        public const string ReplyPart = "replyPart";
        public const string Cancel = "cancel";
        public const string Event = "event";
        public const string Gap = "gap";
        public const string Taken = "taken";
    }

    /// <summary>The <c>kind</c> of an event on the execution stream.</summary>
    public static class Events
    {
        public const string Output = "output";
        public const string Object = "object";
        public const string Error = "error";
        public const string Xray = "xray";
        public const string Complete = "complete";
        public const string Job = "job";
    }

    /// <summary>Error codes a reply carries; the daemon maps them back to the exceptions the in-process path throws.</summary>
    public static class Errors
    {
        public const string Busy = "busy";
        public const string Stopping = "stopping";
        public const string Abandoned = "abandoned";
        public const string CwdSync = "cwd-sync";
        public const string UnknownMethod = "unknown-method";
        public const string BadRequest = "bad-request";
        public const string Internal = "internal";
        public const string Cancelled = "cancelled";
        /// <summary>The answer is larger than this link carries (<see cref="MaxReplyBytes"/>, or one frame for a daemon that takes no parts).</summary>
        public const string TooLarge = "too-large";
    }

    /// <summary>
    /// A host's pipe: <c>bpsh-v&lt;major&gt;-&lt;10 hex of user and instance&gt;-&lt;host id&gt;</c>. Short, because on
    /// Unix the launcher turns it into a socket in the private runtime directory (<see cref="BeagleTerm.Utilities.HostPipeEndpoint"/>,
    /// bounded by <c>sun_path</c>);
    /// the user is in it because pipe names are machine-wide on Windows (the pipe is current-user-only
    /// as well).
    /// </summary>
    public static string PipeName(string instance, string user, string hostId)
    {
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "\n" + instance)))[..10].ToLowerInvariant();
        return $"bpsh-v{Version}-{scope}-{hostId}";
    }

    /// <summary>A new host id: 12 hex digits.</summary>
    public static string NewHostId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// What every payload is written with: the daemon's client options (camelCase, nulls omitted, enums
    /// by name through their own converters), so a DTO crosses the host link exactly as it then crosses
    /// to a client.
    /// </summary>
    public static JsonSerializerOptions Json => BeagleTerm.Terminal.JsonRpcProtocol.SerializerOptions;

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Json);

    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Json);
}

/// <summary>
/// Turns what came off the wire into the plain values the daemon's in-process path produced. A
/// <see cref="JsonElement"/> left in an <see cref="ObjectData"/>'s properties would re-serialize the
/// same, but <c>SecretText.Redact</c> walks dictionaries and lists, not JSON elements: a secret in a
/// nested property would pass unredacted. So every value is made a string, long, double, decimal,
/// bool, null, <c>Dictionary&lt;string, object?&gt;</c> or <c>List&lt;object?&gt;</c>.
/// </summary>
internal static class PlainJson
{
    public static object? ToPlain(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l
            : element.TryGetDecimal(out var m) && m.ToString(System.Globalization.CultureInfo.InvariantCulture) == element.GetRawText() ? m
            : element.GetDouble(),
        JsonValueKind.Array => element.EnumerateArray().Select(ToPlain).ToList(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ToPlain(p.Value), StringComparer.Ordinal),
        _ => element.GetRawText(),
    };

    public static object? ToPlain(object? value) => value switch
    {
        JsonElement e => ToPlain(e),
        JsonNode n => ToPlain(JsonSerializer.SerializeToElement(n)),
        _ => value,
    };

    /// <summary>The object, its properties and its children with every JSON value made plain.</summary>
    public static ObjectData Normalize(ObjectData data)
    {
        var properties = new Dictionary<string, object?>(data.Properties.Count, StringComparer.Ordinal);
        foreach (var (k, v) in data.Properties) properties[k] = ToPlain(v);
        return data with
        {
            Properties = properties,
            Children = data.Children?.Select(Normalize).ToList(),
        };
    }

    public static List<ObjectData> Normalize(IEnumerable<ObjectData> rows) => rows.Select(Normalize).ToList();
}

/// <summary>One job as the host reports it: what the daemon needs to build a <c>job.*</c> notification or a list row.</summary>
internal sealed record JobSnapshot(int Id, Guid InstanceId, string Name, string State, bool HasMoreData,
    string? Command, DateTime? StartTime, DateTime? EndTime, bool Seen = false)
{
    public static JobSnapshot Of(BeagleTerm.PowerShell.BeagleJob job) =>
        new(job.Id, job.InstanceId, job.Name, job.State.ToString(), job.HasMoreData, job.Command, job.StartTime, job.EndTime, job.Seen);
}

/// <summary>A job's output as a cursor or consuming read returns it, already projected to what a list can show.</summary>
internal sealed record JobOutputSnapshot(List<object?> Output, List<string> Errors, List<string> Warnings,
    bool HasMoreData, int DroppedCount, JobOutputCursorWire? Next);

internal sealed record JobOutputCursorWire(int Output, int Errors, int Warnings);

/// <summary>What a host says about its runspace in <c>welcome</c> (and once more after a bind).</summary>
internal sealed record RunspaceHostInfo
{
    public string? PsVersion { get; init; }
    public string Cwd { get; init; } = "";
    public string HostName { get; init; } = "";
    public bool PsBashLoaded { get; init; }
    public string? PsBashError { get; init; }
    public string PsBashRcSource { get; init; } = "none";
    public string? LoginShell { get; init; }
    public string? ShellVersion { get; init; }
}

/// <summary>An execution the host is running when a client says hello: what an adopter resumes.</summary>
internal sealed record RunningExecution(string ExecutionId, string Command);

/// <summary>How an execution ended, as the <c>complete</c> event carries it.</summary>
internal sealed record ExecutionFault(string Kind, string Message, string? Path = null, string? Reason = null);
