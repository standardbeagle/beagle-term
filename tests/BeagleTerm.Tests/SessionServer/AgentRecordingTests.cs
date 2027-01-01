using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What agent CLIs really wrote to their terminal (Fixtures/AgentRecordings), fed through the daemon as their PTY would: at each
/// marked place the terminal must be in the state a person saw there. The table of agents, versions and dates is
/// docs/features/agent-states.md. One line of a recording is the agent (first), its output (<c>o</c>), a key the user pressed
/// (<c>i</c>), or the state expected there (<c>expect</c>, with the agent's own report as <c>record</c> where it makes one).
/// </summary>
public class AgentRecordingTests
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "AgentRecordings");

    public static TheoryData<string> Recordings()
    {
        var all = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.jsonl").Order(StringComparer.Ordinal)) all.Add(Path.GetFileNameWithoutExtension(file));
        return all;
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public async Task ARecordedAgent_IsInTheStateAPersonSaw(string recording)
    {
        var lines = (await File.ReadAllLinesAsync(Path.Combine(Folder, recording + ".jsonl"))).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var agent = lines[0].GetProperty("agent").GetString()!;
        using var term = new FedTerminal(agent);
        Assert.Equal(agent, term.Process.DetectedAgent);

        var at = 0;
        var expected = new List<string>();
        var got = new List<string>();
        foreach (var line in lines.Skip(1))
        {
            if (line.TryGetProperty("o", out var output)) await term.FeedAsync(output.GetString()!);
            else if (line.TryGetProperty("i", out var key)) term.Process.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(key.GetString()!)), fromUser: true);
            else
            {
                at++;
                // The screen of an agent is read once it has been quiet for a moment.
                var state = term.Process.CurrentActivity(DateTime.UtcNow.AddSeconds(30))?.State;
                expected.Add($"{at}: {line.GetProperty("expect").GetString()} {(line.TryGetProperty("record", out var r) ? r.GetString() : "")}");
                got.Add($"{at}: {state} {Said(term.Process)}");
            }
        }
        Assert.True(at > 0, "a recording that expects nothing proves nothing");
        Assert.Equal(expected, got);
    }

    /// <summary>The agent's own report that is in force: a blocked child record before its root's.</summary>
    private static string Said(ManagedProcess process) =>
        process.ProgramStatus.OrderByDescending(v => v.Record.State == ProgramStatusProtocol.Blocked).ThenBy(v => v.Record.Id is not null)
            .Select(v => v.Record.State + (v.Record.Kind is { } kind ? "/" + kind : "")).FirstOrDefault() ?? "";
}
