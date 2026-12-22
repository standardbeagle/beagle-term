using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The user's <c>keys.kdl</c> (docs/features/leader-key.md): <c>keys:config:get</c> answers
/// <c>keys:config {leader, binds, problems}</c>. This only reads the file; which commands and keys
/// exist is the window's command tree, which says what it cannot apply.
///
/// <code>
/// leader "ctrl+b"
/// bind "j" "desktop:next"        // at the top level
/// group "pane" {
///     bind "s" "pane:split"      // inside a group
/// }
/// </code>
/// </summary>
internal sealed class KeyConfigHandler(MessageSender sender, string? path = null) : IMessageHandler
{
    internal const int MaxBytes = 64 * 1024;

    public sealed record Bind(string Key, string Id, string? In, string Source);

    public sealed record Config(string? Leader, IReadOnlyList<Bind> Binds, IReadOnlyList<string> Problems);

    public void Register(Action<string, Func<JsonElement, Task>> register) =>
        register("keys:config:get", payload =>
        {
            var config = Load(path ?? BeagleTermPaths.KeysConfigPath);
            sender.ReplyAs("keys:config", RequestIds.From(payload), new Dictionary<string, object?>
            {
                ["leader"] = config.Leader,
                ["binds"] = config.Binds.Select(b => new { key = b.Key, id = b.Id, @in = b.In, source = b.Source }).ToArray(),
                ["problems"] = config.Problems,
            });
            return Task.CompletedTask;
        });

    internal static Config Load(string file)
    {
        var name = Path.GetFileName(file);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return new Config(null, [], []);
            if (info.Length > MaxBytes) return new Config(null, [], [$"{name} is larger than {MaxBytes / 1024} KB and was not read"]);
            return Parse(File.ReadAllText(file), name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[keys] cannot read the key bindings: {ex.GetType().Name}");
            return new Config(null, [], [$"{name} could not be read"]);
        }
    }

    internal static Config Parse(string text, string name)
    {
        string? leader = null;
        var binds = new List<Bind>();
        var problems = new List<string>();
        try
        {
            var reader = new KdlReader(text);
            while (reader.TryReadNode(out var node, out var value))
            {
                switch (node)
                {
                    case "leader" when value is not null:
                        leader = value;
                        break;
                    case "bind":
                        ReadBind(ref reader, value, null);
                        break;
                    case "group" when value is not null && reader.TryEnterCurrentBlock():
                        while (reader.TryReadNode(out var inner, out var key))
                        {
                            if (inner == "bind") ReadBind(ref reader, key, value);
                            else
                            {
                                problems.Add($"{name}: \"{inner}\" does not belong in a group");
                                reader.SkipBlock();
                            }
                        }
                        break;
                    default:
                        problems.Add($"{name}: \"{node}\" is not understood");
                        reader.SkipBlock();
                        break;
                }
            }
            if (!reader.IsAtEnd()) problems.Add($"{name}: the rest of the file could not be read");
        }
        catch (FormatException)
        {
            problems.Add($"{name}: a quoted string is not closed");
        }
        return new Config(leader, binds, problems);

        void ReadBind(ref KdlReader reader, string? key, string? group)
        {
            var more = new List<string>();
            reader.ReadMoreArguments(more);
            if (key is null || more.Count != 1) problems.Add($"{name}: a bind takes a key and a command, as bind \"j\" \"desktop:next\"");
            else binds.Add(new Bind(key, more[0], group, $"{name} bind \"{key}\""));
        }
    }
}
