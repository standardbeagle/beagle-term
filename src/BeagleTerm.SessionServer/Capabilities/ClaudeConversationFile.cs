using System.Buffers;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>What the resume list shows of one conversation, as its file says it.</summary>
internal sealed record ClaudeConversationFacts(string Cwd, string? Branch, string Title);

/// <summary>
/// Reads what the resume list needs of one Claude Code transcript from its two ends, never the whole file: some are over a
/// gigabyte. Measured on 349 transcripts (28 Dec 2026): the first line with a folder begins within 399 KB, the last title within
/// 33 KB of the end.
/// </summary>
internal static class ClaudeConversationFile
{
    internal const int HeadBytes = 512 * 1024;
    /// <summary>Read first: most conversations say all of it here.</summary>
    private const int FirstBytes = 64 * 1024;
    internal const int TailBytes = 64 * 1024;
    internal const int MaxTitleChars = 160;

    /// <summary>Null when nobody said anything in it, or no folder is recorded: there is nothing to resume.</summary>
    internal static ClaudeConversationFacts? Read(string path, string projectDirName)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(HeadBytes);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            var length = stream.Length;
            var head = new Head(projectDirName);
            var read = stream.ReadAtLeast(buffer.AsSpan(0, FirstBytes), FirstBytes, throwOnEndOfStream: false);
            // The last line may be cut off, or still being written: it does not parse then, and is left out.
            Lines(buffer.AsSpan(0, read), head.Take);
            var whole = length <= read;
            if (!head.Complete && !whole)
            {
                read += stream.ReadAtLeast(buffer.AsSpan(read, HeadBytes - read), HeadBytes - read, throwOnEndOfStream: false);
                Lines(buffer.AsSpan(0, read), head.Take);
                whole = length <= read;
            }
            if (head.Cwd is not { } cwd) return null;

            var tail = new Tail();
            if (whole) Lines(buffer.AsSpan(0, read), tail.Take);
            else
            {
                stream.Seek(Math.Max(0, length - TailBytes), SeekOrigin.Begin);
                read = stream.ReadAtLeast(buffer.AsSpan(0, TailBytes), TailBytes, throwOnEndOfStream: false);
                Lines(buffer.AsSpan(0, read), tail.Take);
            }
            var title = OneLine(tail.Title) ?? OneLine(head.FirstMessage) ?? OneLine(tail.LastPrompt);
            return title is null ? null : new(cwd, tail.Branch ?? head.Branch, title);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Read back for a preview: tool output between two messages can be long.</summary>
    internal const int PreviewBytes = 2 * 1024 * 1024;
    internal const int MaxPreviewed = 8;
    internal const int MaxPreviewChars = 600;

    /// <summary>The last messages of a conversation's main thread, oldest first, with the secrets this host keeps left out.</summary>
    internal static ClaudeConversationPreview Preview(string path)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(PreviewBytes);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            var from = Math.Max(0, stream.Length - PreviewBytes);
            stream.Seek(from, SeekOrigin.Begin);
            var read = stream.ReadAtLeast(buffer.AsSpan(0, PreviewBytes), PreviewBytes, throwOnEndOfStream: false);
            var last = new Queue<ClaudeConversationSaid>();
            var earlier = from > 0;
            Lines(buffer.AsSpan(0, read), line =>
            {
                if (SaidIn(line) is not { } said) return;
                last.Enqueue(said);
                if (last.Count <= MaxPreviewed) return;
                last.Dequeue();
                earlier = true;
            });
            return new([.. last.Select(s => s with { Text = Short(s.Text) })], earlier);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static ClaudeConversationSaid? SaidIn(JsonElement line)
    {
        if (Text(line, "type") is not ("user" or "assistant") || Is(line, "isSidechain") || Is(line, "isMeta") || Is(line, "isCompactSummary")
            || !line.TryGetProperty("message", out var message) || ClaudeTerminalToChat.UserText(message) is not { } text) return null;
        return new(Text(line, "type")!, text, Text(line, "timestamp"));
    }

    private static string Short(string text)
    {
        // Redacted before the cut that is shown, which could leave half a key that no longer looks like one.
        var clean = SecretText.Redact(ChatThread.Cut(text.Trim(), 4 * MaxPreviewChars));
        return clean.Length <= MaxPreviewChars ? clean : ChatThread.Cut(clean, MaxPreviewChars) + "…";
    }

    private delegate void Taker(JsonElement line);

    private static void Lines(ReadOnlySpan<byte> bytes, Taker take)
    {
        while (!bytes.IsEmpty)
        {
            var newline = bytes.IndexOf((byte)'\n');
            var line = newline < 0 ? bytes : bytes[..newline];
            bytes = newline < 0 ? [] : bytes[(newline + 1)..];
            if (line.Length < 2 || line[0] != (byte)'{') continue;
            try
            {
                var reader = new Utf8JsonReader(line);
                using var doc = JsonDocument.ParseValue(ref reader);
                take(doc.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
    }

    private static string? Text(JsonElement line, string name) =>
        line.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static bool Is(JsonElement line, string name) => line.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? BranchOf(JsonElement line) => Text(line, "gitBranch") is { } branch and not "HEAD" ? branch : null;

    private sealed class Head(string projectDirName)
    {
        private bool _own;
        public string? Cwd { get; private set; }
        public string? Branch { get; private set; }
        public string? FirstMessage { get; private set; }
        public bool Complete => _own && FirstMessage is not null;

        public void Take(JsonElement line)
        {
            // The folder it was started in is the one its file is kept under; the agent may go to others later.
            if (!_own && Text(line, "cwd") is { } cwd && Path.IsPathFullyQualified(cwd))
            {
                _own = ClaudeSessionDirectory.Encode(cwd) == projectDirName;
                if (_own || Cwd is null) (Cwd, Branch) = (cwd, BranchOf(line));
            }
            if (FirstMessage is null && Text(line, "type") == "user" && !Is(line, "isSidechain") && !Is(line, "isMeta")
                && line.TryGetProperty("message", out var message))
                FirstMessage = ClaudeTerminalToChat.UserText(message);
        }
    }

    private sealed class Tail
    {
        public string? Title { get; private set; }
        public string? LastPrompt { get; private set; }
        public string? Branch { get; private set; }

        public void Take(JsonElement line)
        {
            // Each is written again as it changes: the last one counts.
            switch (Text(line, "type"))
            {
                case "ai-title": Title = Text(line, "aiTitle") ?? Title; break;
                case "last-prompt": LastPrompt = Text(line, "lastPrompt") ?? LastPrompt; break;
                default: Branch = BranchOf(line) ?? Branch; break;
            }
        }
    }

    /// <summary>A title or name as the list shows it: one line, no secrets, not too long. Null when nothing is left.</summary>
    internal static string? OneLine(string? text)
    {
        if (text is null) return null;
        // A first message can be a pasted file: what follows the first lines never shows.
        var start = ChatThread.Cut(text.TrimStart(), 4 * MaxTitleChars);
        // Before the second cut, which could leave half a key that no longer looks like one.
        var line = string.Join(' ', SecretText.Redact(start).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length == 0 ? null : line.Length <= MaxTitleChars ? line : ChatThread.Cut(line, MaxTitleChars) + "…";
    }
}
