using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Start;

/// <summary>
/// E2E only: the start page's sources read a folder the test writes, never the machine the test runs on. The folder may hold
/// <c>registry.json</c> (<c>{"HKCU\\…": {"name": "value"}}</c>; without it nothing in the registry is there),
/// <c>ssh_config</c>, <c>path/</c> (the only PATH folder) and <c>answers.json</c> (<c>{"wsl": 3000, "ssh": "fail"}</c>: that
/// many milliseconds before the source answers, or a failure). Read afresh by every look. Off on the default instance.
/// </summary>
internal static class StartE2e
{
    public const string FolderVariable = "BEAGLE_E2E_START_FOLDER";

    public static string? FolderFor(Func<string, string?> read, bool isDefaultInstance) =>
        !isDefaultInstance && read(FolderVariable) is { Length: > 0 } folder ? folder : null;

    public static IReadOnlyList<IStartSource> Sources(string folder)
    {
        var registry = new FileRegistry(Path.Combine(folder, "registry.json"));
        var computer = new StartComputer(() => [Path.Combine(folder, "path")], Path.Combine(folder, "ssh_config"), registry,
            file => File.ReadAllText(file).Trim());
        return [.. StartPlaces.Of(computer).Select(s => new Answering(s, Path.Combine(folder, "answers.json")))];
    }

    /// <summary>A source that answers when, and whether, the test says.</summary>
    private sealed class Answering(IStartSource source, string answers) : IStartSource
    {
        public string Id => source.Id;

        public StartReading Read()
        {
            if (File.Exists(answers))
            {
                using var said = JsonDocument.Parse(File.ReadAllText(answers));
                if (said.RootElement.TryGetProperty(Id, out var how))
                {
                    if (how.ValueKind != JsonValueKind.Number) throw new IOException("the test made this source fail");
                    Thread.Sleep(Math.Clamp(how.GetInt32(), 0, 30_000));
                }
            }
            return source.Read();
        }
    }

    internal sealed class FileRegistry(string file) : IStartRegistry
    {
        public IReadOnlyList<string>? SubKeys(string path)
        {
            var keys = Keys();
            var under = path + '\\';
            var names = keys.Keys.Where(k => k.StartsWith(under, StringComparison.OrdinalIgnoreCase))
                .Select(k => k[under.Length..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return names.Count > 0 || keys.ContainsKey(path) ? names : null;
        }

        public string? Value(string path, string name) =>
            Keys().TryGetValue(path, out var values) && values.TryGetValue(name, out var value) ? value : null;

        private Dictionary<string, Dictionary<string, string>> Keys() => !File.Exists(file) ? [] : new(
            JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file)) ?? [],
            StringComparer.OrdinalIgnoreCase);
    }
}
