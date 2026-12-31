using System.Collections.Concurrent;
using BeagleTerm.Agents;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// One session server's prompt queues, for the drivers of the chat-queue models: a ChatQueueService over a folder of files, with a clock and
/// agents of the driver's. A second one over the same folder is the next server. A crash is played by leaving the first one alone: its clock
/// stands still, so it does nothing more, and it is disposed with the scenario.
/// </summary>
sealed class QueueServer : IDisposable
{
    public QueueServer(string root, string? heldChat = null, DateTimeOffset? now = null)
    {
        Clock = new(now ?? DateTimeOffset.UtcNow);
        Directory.CreateDirectory(root);
        Files = new TranscriptStore(root, openRead: Open);
        _held = heldChat is null ? null : Files.PathFor(ChatQueueStore.Kind, heldChat);
        Queue = new ChatQueueService(Agent, new ChatQueueStore(Files), (_, _, _) => { }, Clock);
        Queue.LoadRecovered();
    }

    public FakeTimeProvider Clock { get; }
    public QueueAgents Agent { get; } = new();
    public TranscriptStore Files { get; }
    public ChatQueueService Queue { get; }

    private volatile string? _held;
    /// <summary>Another program has let go of the file that it held when this server started.</summary>
    public void LetGo() => _held = null;
    private readonly ConcurrentDictionary<string, byte> _opened = new(StringComparer.Ordinal);
    /// <summary>Whether this server has read the queue file of <paramref name="chat"/>.</summary>
    public bool HasRead(string chat) => _opened.ContainsKey(Files.PathFor(ChatQueueStore.Kind, chat));
    /// <summary>Called on the thread that opens a queue file which nobody holds.</summary>
    public Action? Opening { get; set; }

    private Stream Open(string path)
    {
        if (path == _held) throw new IOException("held by a scanner");
        Opening?.Invoke();
        _opened[path] = 0;
        return SharedFile.OpenRead(path);
    }

    public bool Lists(string chat, string prompt) => StateOf(chat, prompt) is not null;
    public string? StateOf(string chat, string prompt) =>
        Queue.Snapshot(chat).Items.FirstOrDefault(i => (string)i["text"]! == prompt)?["state"] as string;

    private long _turns;
    /// <summary>
    /// The chat's turn ends, and the queue is through with it. The agent then answers something, the queue's prompt or not, unless it
    /// <paramref name="staysIdle"/> when it gets none.
    /// </summary>
    public async Task TurnEndsAsync(string chat, bool staysIdle = false)
    {
        Agent.Idle[chat] = 0;
        await Queue.OnTurnEndedAsync(chat, Interlocked.Increment(ref _turns), AgentTurnOutcomes.Done);
        if (!staysIdle) Agent.Idle.TryRemove(chat, out _);
    }

    /// <summary>The agent of <paramref name="chat"/> did not take <paramref name="message"/>, which ends its turn.</summary>
    public async Task RefusesAsync(string chat, string message, string reason, DateTimeOffset? until = null)
    {
        Agent.Idle[chat] = 0;
        await Queue.OnRefusedAsync(chat, Interlocked.Increment(ref _turns), new ChatRefusal(reason, message, until));
    }

    /// <summary>The chat's agent exits. Its turn ends with that, which is told first.</summary>
    public async Task AgentEndsAsync(string chat)
    {
        await Queue.OnTurnEndedAsync(chat, Interlocked.Increment(ref _turns), AgentTurnOutcomes.Exited);
        await Queue.OnAgentExitedAsync(chat);
    }

    /// <summary>Lets the clock run until <paramref name="done"/>: what a held file kept back is tried again on it.</summary>
    public Task<bool> LaterAsync(Func<bool> done) => Waits.UntilAsync(() =>
    {
        if (done()) return true;
        Clock.Advance(TimeSpan.FromMinutes(1));
        return done();
    });

    public void Dispose()
    {
        Queue.Dispose();
        Files.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }
}

/// <summary>The agents of a <see cref="QueueServer"/>'s chats. Each is in a turn unless it is <see cref="Idle"/>, and starts one when it is told to.</summary>
sealed class QueueAgents : IChatQueueAgent
{
    public ConcurrentDictionary<string, byte> Idle { get; } = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _given = new();
    /// <summary>Called when a prompt is handed over, before the agent takes it.</summary>
    public Action? Taking { get; set; }

    public int Given(string prompt) => _given.Count(p => p == prompt);

    public bool IsTurnRunning(string chatId) => !Idle.ContainsKey(chatId);
    public bool HasPendingQuestion(string chatId) => false;
    public void Interrupt(string chatId) { }
    public void StartTurn(string chatId, string text, Action accepted)
    {
        if (IsTurnRunning(chatId)) throw new InvalidOperationException("a turn is running");
        Taking?.Invoke();
        Idle.TryRemove(chatId, out _);
        accepted();
        _given.Enqueue(text);
    }
}

/// <summary>The queue files of a scenario, read past any server.</summary>
sealed class QueueFiles(string root)
{
    public sealed record QueueFile(string Chat, TranscriptHeader Header, List<ChatQueueItem> Items)
    {
        public bool Lists(string prompt) => Items.Any(i => i.Text == prompt);
    }

    private T With<T>(Func<TranscriptStore, T> use)
    {
        var store = new TranscriptStore(root);
        try { return use(store); }
        finally { store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10)); }
    }

    public List<QueueFile> All() => With(store => store.LoadAll(ChatQueueStore.Kind)
        .Select(t => new QueueFile(t.Header.Key!, t.Header, t.Lines.Select(ChatQueueItem.FromLine).OfType<ChatQueueItem>().ToList())).ToList());

    public QueueFile? Of(string chat) => All().Find(f => f.Chat == chat);

    /// <summary>Whether an empty file beside the queue's own says that it is behind.</summary>
    public bool IsMarked(string chat) => File.Exists(Path.ChangeExtension(PathOf(chat), ".unsure"));

    public string PathOf(string chat) => With(store => store.PathFor(ChatQueueStore.Kind, chat));

    /// <summary>The file as a server would have left it that wrote another header.</summary>
    public void Rewrite(QueueFile file, TranscriptHeader header) => With(store =>
    {
        store.ResetAsync(ChatQueueStore.Kind, file.Chat, header, file.Items.Select(i => i.ToLine()).ToList()).Wait(TimeSpan.FromSeconds(10));
        return 0;
    });
}
