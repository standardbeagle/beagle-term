using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>What Settings shows of the switch. <paramref name="Why"/> it is off although the user left it on, or null.</summary>
/// <param name="Supported">False where the operating system does not protect the key: nothing is ever saved here.</param>
/// <param name="UntilRestart">The key is only in memory: a restart of the computer makes what was saved unreadable.</param>
internal sealed record SavedScreensState(bool Supported, bool On, string? Why, bool UntilRestart = false);

/// <summary>
/// One choice of the switch: made on the computer <paramref name="By"/> (a name of no meaning), at <paramref name="At"/> by that
/// computer's clock (Unix milliseconds). The same two are the same choice, over however many computers it was told.
/// </summary>
internal sealed record SavedScreensChoice(bool On, string By, long At);

/// <summary>The choice that holds here.</summary>
/// <param name="Choice">Null when nobody chose: the default holds, which is the same on every host.</param>
/// <param name="Age">How long ago it was made, in milliseconds; null when nobody knows. Clocks differ, so this is what is told.</param>
/// <param name="Unreadable">There may be a choice, and it cannot be read now.</param>
internal sealed record SavedScreensAsked(SavedScreensChoice? Choice, long? Age, bool Unreadable);

/// <summary>What a terminal showed, and the command its shell was given last, when it could be told (<see cref="LastCommand"/>).</summary>
internal sealed record SavedScreen(string Rows, string? Command);

/// <summary>
/// The last lines of each terminal, encrypted, for the one that is reopened in its place after a restart
/// (docs/design/windows-local-persistence.md §6.1). One file a terminal, under a key of its own that Windows protects for this
/// user (DPAPI), or that Linux keeps in memory only (<see cref="MemoryKeyProtector"/>). Where the operating system does not protect the key, or it cannot be opened, nothing is saved: a terminal's
/// screen can hold anything that was ever printed, so there is no plain form of it.
/// <para>
/// A file lives as long as the <see cref="RestartRecord"/> leads to it (<see cref="Sweep"/>), and goes at once when the user
/// closes the terminal or turns this off. Both are checked under the lock a write holds to its end, so a pass that read a
/// screen before cannot bring it back (statewalk model restart-screen). Content is never logged.
/// </para>
/// </summary>
/// <param name="protector">What wraps the key; null where the operating system has no such protection.</param>
/// <param name="policy">The administrator's word (<see cref="OrganizationPolicy"/>): it only ever turns this off.</param>
/// <param name="secrets">The values lent to this server, which are not kept (<see cref="SecretRedactor.RedactRows"/>).</param>
internal sealed class RestartScreens(string directory, string settingsPath, ISecretKeyProtector? protector, Func<PolicyAnswer> policy,
    TimeProvider? time = null, DiskSpaceGuard? space = null, Func<RedactionSet>? secrets = null)
{
    internal const string PolicyValue = "SaveTerminalScreens";
    internal const string SettingsFileName = "saved-screens.json";
    internal const string Extension = ".screen";
    /// <summary>Its own name: a folder the user chose may hold the vault's key too.</summary>
    internal const string KeyFileName = "screens.key.dpapi";
    internal const int MaxFiles = 128;
    internal const string ByOrganization = "organization", PolicyUnreadable = "policy-unreadable", NoKey = "no-key", SettingUnreadable = "setting-unreadable";
    /// <summary>A terminal that keeps printing is written this often at most.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(50);

    /// <summary>A file this new may be another server's, whose record is about to name it. What a user closes goes at once (<see cref="Delete"/>).</summary>
    internal static readonly TimeSpan Unnamed = TimeSpan.FromMinutes(2);

    private static readonly byte[] Magic = "BTS1"u8.ToArray();
    private const int NonceBytes = 12, TagBytes = 16;
    /// <summary>Between the last command and the lines: <see cref="PastText.Clean"/> leaves none in either.</summary>
    private const char CommandEnd = '\0';
    private const int MaxCommandBytes = 4 * (LastCommand.MaxChars + 2);

    private readonly object _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DiskSpaceGuard _space = space ?? new(directory, DiskSpaceGuard.FloorFromEnvironment(), "saved terminal screens");
    private readonly ISecretKeyProtector? _protector = protector is { IsOsProtected: true } ? protector : null;
    private readonly Func<RedactionSet> _secrets = secrets ?? (() => SecretLeaseCache.Process.Redaction);
    /// <summary>What this server wrote for its terminals: the screen's revision, when, and a hash of the lines; null for a cleared one, which has no file.</summary>
    private readonly Dictionary<string, (long Revision, long At, byte[]? Lines)> _saved = new(StringComparer.Ordinal);
    /// <summary>Closed by the user while a pass had their screen in hand.</summary>
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    /// <summary>The last command read off each terminal, for when its output has pushed it out of the lines that are kept.</summary>
    private readonly Dictionary<string, string?> _commands = new(StringComparer.Ordinal);
    private readonly HashSet<string> _said = new(StringComparer.Ordinal);
    private byte[]? _key;
    /// <summary>Which key <see cref="_saved"/> was written under.</summary>
    private byte[]? _savedUnder;
    /// <summary>For another server on the same data, which holds the files for moments only.</summary>
    internal TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(2);
    private bool _keyFailed;
    private bool? _on;
    /// <summary>Who made the choice <see cref="_on"/>, when by their clock and by this one's; and whether anybody chose at all.</summary>
    private string _by = "";
    private long _at, _here;
    private bool _chosen;
    /// <summary>A choice nobody knows the time of: older than any other.</summary>
    private const long Timeless = 1;
    /// <summary>This computer, as others are told: made up once and kept with the setting. And the time of its last own choice, which every later one is after, also when the clock was set back.</summary>
    private string _own = Guid.NewGuid().ToString("N");
    private long _ownAt;
    /// <summary>Since when this server knows the administrator's off.</summary>
    private long _policySince;
    /// <summary>The user's choice that could not be written down: it holds until this server ends.</summary>
    private bool _onIsKeptHere;
    private bool _settingUnreadable;
    private PolicyAnswer _policy = PolicyAnswer.None;

    /// <param name="Here">When, by this computer's clock.</param>
    private sealed record Setting(bool On, string? By = null, long At = 0, long Here = 0, string? Own = null, long OwnAt = 0);

    /// <summary>For this server: Windows' protection, Linux' memory, or none.</summary>
    /// <param name="forTests">A test's server leaves no key in the user's runtime folder.</param>
    internal static RestartScreens In(string directory, string dataDirectory, bool forTests = false) => new(directory, Path.Combine(dataDirectory, SettingsFileName),
        OperatingSystem.IsWindows() ? new DpapiKeyProtector(KeyFileName) : OperatingSystem.IsLinux() && !forTests ? MemoryKeyProtector.ForThisUser() : null, () => OrganizationPolicy.Read(PolicyValue));

    /// <summary>
    /// Saving is switched on, by the user or by default, and no administrator forbids it. True also while it does not work (no key, a
    /// setting that cannot be read): whoever left it on expects the text to be there.
    /// </summary>
    public bool IsWanted
    {
        get
        {
            lock (_gate)
            {
                if (_protector is null) return false;
                AskPolicyLocked();
                AskAgainLocked();
                return _policy != PolicyAnswer.Off && (OnLocked() || _settingUnreadable);
            }
        }
    }

    public SavedScreensState State
    {
        get
        {
            lock (_gate)
            {
                if (_protector is null) return new(false, false, null);
                AskPolicyLocked();
                AskAgainLocked();
                var on = OnLocked();
                var why = _policy switch
                {
                    PolicyAnswer.Off => ByOrganization,
                    PolicyAnswer.Unreadable => PolicyUnreadable,
                    _ => _settingUnreadable ? SettingUnreadable : on && _keyFailed ? NoKey : null,
                };
                return new(true, on && why is null, why, UntilRestart: _protector is MemoryKeyProtector);
            }
        }
    }

    /// <summary>What a window tells the hosts it is connected to: the user's choice, or the administrator's off.</summary>
    public SavedScreensAsked Asked
    {
        get
        {
            lock (_gate)
            {
                AskPolicyLocked();
                AskAgainLocked();
                var on = OnLocked();
                if (_policy == PolicyAnswer.Off) return new(new(false, _own + ":organization", _policySince), Math.Max(0, Now() - _policySince), false);
                // The user's off holds whatever the administrator says.
                if (_settingUnreadable || _policy == PolicyAnswer.Unreadable && !(_chosen && !on)) return new(null, null, true);
                if (!_chosen) return new(null, null, false);
                var here = HereLocked();
                return new(new(on, _by, _at), here <= Timeless ? null : Math.Max(0, Now() - here), false);
            }
        }
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>When the choice that stands was made. After now, when the clock was set back since: then an off counts as new, and an on as old, so that no off is lost.</summary>
    private long HereLocked()
    {
        var now = Now();
        return _here <= now ? _here : _on == false ? now : Timeless;
    }

    /// <summary>The user's switch, pressed on this computer. Off deletes every file and the key. False when the choice could not be kept on disk; it holds until the server ends.</summary>
    public bool Set(bool on)
    {
        lock (_gate)
        {
            // The user's word: also when the other server keeps the files too long.
            using var held = TryHold();
            AskAgainLocked();
            OnLocked();
            var now = Now();
            _ownAt = Math.Max(now, _ownAt + 1);
            return SetLocked(new(on, _own, _ownAt), now);
        }
    }

    /// <summary>
    /// A choice made on another computer, told by its window. The newest choice counts, and of two at the same time an off
    /// (statewalk model saved-screens-on-hosts): choices of one computer are compared by its own clock, others by their age.
    /// False when it has to be told again: it was not kept on disk, or the choice that stands here cannot be read and may be an off.
    /// </summary>
    public bool Take(SavedScreensChoice told, long? age)
    {
        lock (_gate)
        {
            // Another server on the same data writes no off between the reading and the writing.
            using var held = TryHold();
            AskAgainLocked();
            OnLocked();
            if ((_settingUnreadable || held is null) && told.On) return false;
            var here = age is { } ms ? Math.Clamp(Now() - ms, Timeless, Now()) : Timeless;
            if (_chosen && !_settingUnreadable)
            {
                if (told.By == _by)
                {
                    if (told.At < _at || told.At == _at && !_onIsKeptHere) return true;
                }
                else if (HereLocked() is var stands && (here < stands || here == stands && (told.On || _on == false))) return true;
            }
            return SetLocked(told, here);
        }
    }

    private bool SetLocked(SavedScreensChoice choice, long here)
    {
        var on = choice.On;
        (_on, _by, _at, _here, _chosen, _onIsKeptHere, _settingUnreadable) = (on, choice.By, choice.At, here, true, true, false);
        if (!on) DeleteAllLocked();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            OwnerOnlyFile.WriteAllText(settingsPath + ".tmp", JsonSerializer.Serialize(new Setting(on, choice.By, choice.At, here, _own, _ownAt)), flushToDisk: true);
            File.Move(settingsPath + ".tmp", settingsPath, overwrite: true);
            _onIsKeptHere = false;
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"restart-screens: the setting was not saved ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>Before each pass: whether anything may be saved now. An administrator's off takes what was saved with it.</summary>
    public bool Begin()
    {
        lock (_gate)
        {
            AskPolicyLocked();
            AskAgainLocked();
            var on = OnLocked();
            // Also where this server could save nothing: one before it may have.
            if (_policy == PolicyAnswer.Off || !on && !_settingUnreadable) DeleteAllLocked();
            if (!MaySaveLocked()) return false;
            ForgetWhatIsGoneLocked();
            return true;
        }
    }

    /// <summary>Whether the screen of this terminal changed since it was saved, and that is long enough ago.</summary>
    public bool Wants(string id, long revision)
    {
        lock (_gate)
            return MaySaveLocked() && (!_saved.TryGetValue(id, out var was)
                || was.Revision != revision && _time.GetElapsedTime(was.At) >= Interval);
    }

    /// <summary>What the terminal shows now is what was saved, and can be opened: the key may have gone since (<see cref="MemoryKeyProtector"/>).</summary>
    public bool IsSaved(string id, long revision)
    {
        lock (_gate)
            return _saved.TryGetValue(id, out var was) && was.Revision == revision
                && (was.Lines is null || KeyLocked() is not null && _saved.ContainsKey(id));
    }

    /// <summary>This server wrote the terminal's own file, so no earlier one stands for it any more.</summary>
    public bool Has(string id) { lock (_gate) return _saved.ContainsKey(id); }

    /// <param name="running">A program runs in front of the terminal's shell (<see cref="LastCommand.In"/>).</param>
    /// <returns>Whether these lines, or newer ones, are what stands on disk for the terminal.</returns>
    public bool Save(string id, string rows, long revision, bool running = false)
    {
        // Values lent to this server: what the stream's redaction could not see whole, because a colour or a line's end split it.
        var set = _secrets();
        var text = PastText.Clean(rows, kept => SecretRedactor.RedactRows(set, kept));
        var (found, command) = LastCommand.In(text, running);
        var full = PastText.IsFull(text);
        text = PastText.Clean(text, SavedLines.WithoutCredentials);
        lock (_gate)
        {
            if (!MaySaveLocked() || _closed.Contains(id)) return false;
            // A stop reads the screens beside a pass that is under way: the older reading does not replace the newer one.
            if (_saved.TryGetValue(id, out var was) && was.Revision > revision) return true;
            if (found) _commands[id] = command;
            // Lines are missing because there were too many, not because the user cleared them.
            else if (full) command = _commands.GetValueOrDefault(id);
            else _commands.Remove(id);
            var plain = text.Length == 0 ? "" : command + CommandEnd + text;
            var lines = text.Length == 0 ? null : SHA256.HashData(Encoding.UTF8.GetBytes(plain));
            if (lines is not null && was.Lines is { } same && same.AsSpan().SequenceEqual(lines) && KeyLocked() is not null && _saved.ContainsKey(id))
            {
                // A full-screen program draws above them, and they stay as they were.
                _saved[id] = (revision, _time.GetTimestamp(), lines);
                return true;
            }
            var path = PathOf(id);
            var tmp = path + ".tmp";
            try
            {
                if (text.Length == 0)
                {
                    // The user cleared it: what it showed before is not kept either.
                    File.Delete(path);
                }
                else
                {
                    var room = _space.HasRoom(out var note);
                    if (note is not null) ServerLog.Log("restart-screens: " + note);
                    if (!room || KeyLocked() is not { } key) return false;
                    if (!File.Exists(path) && OwnFiles().Count(f => f.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) >= MaxFiles)
                    {
                        Say("full", $"{MaxFiles} terminals are saved; more are not");
                        return false;
                    }
                    var bytes = Seal(key, id, plain);
                    WriteThrough(tmp, bytes);
                    if (!File.ReadAllBytes(tmp).AsSpan().SequenceEqual(bytes)) throw new IOException("the staged file does not read back");
                    File.Move(tmp, path, overwrite: true);
                }
                _saved[id] = (revision, _time.GetTimestamp(), lines);
                return true;
            }
            catch (Exception ex)
            {
                // The file before it stands; the next pass tries again.
                Say("save", $"not saved ({ex.GetType().Name})");
                TryDelete(tmp);
                return false;
            }
        }
    }

    /// <summary>The lines of <see cref="Read"/> alone.</summary>
    public string? Load(string id) => Read(id)?.Rows;

    /// <summary>What a terminal showed; null when there is nothing to show, or nothing may be shown.</summary>
    public SavedScreen? Read(string id)
    {
        lock (_gate)
        {
            if (_protector is null) return null;
            AskAgainLocked();
            if (!OnLocked()) return null;
            AskPolicyLocked();
            if (_policy == PolicyAnswer.Off) return null;
            try
            {
                var file = new FileInfo(PathOf(id));
                if (!file.Exists || file.Length > Magic.Length + NonceBytes + TagBytes + PastText.MaxBytes + MaxCommandBytes || KeyLocked() is not { } key) return null;
                var plain = Open(key, id, File.ReadAllBytes(file.FullName));
                var end = plain.IndexOf(CommandEnd);
                return new(plain[(end + 1)..], end > 0 ? plain[..end] : null);
            }
            catch (Exception ex)
            {
                Say("load", $"a saved screen could not be opened ({ex.GetType().Name}); the terminal opens without it");
                return null;
            }
        }
    }

    /// <summary>The user closed it, or it is lost for good.</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            _closed.Add(id);
            _saved.Remove(id);
            _commands.Remove(id);
            TryDelete(PathOf(id));
        }
    }

    /// <summary>
    /// After the record is on disk: a file it does not lead to is nobody's. Never before, or a server that ends in between
    /// leaves a terminal with neither its old file nor its new one.
    /// </summary>
    public void Sweep(IReadOnlySet<string> named, IReadOnlyCollection<string> running)
    {
        lock (_gate)
        {
            var live = running.ToHashSet(StringComparer.Ordinal);
            _closed.RemoveWhere(id => !live.Contains(id));
            foreach (var gone in _saved.Keys.Where(id => !live.Contains(id)).ToList()) _saved.Remove(gone);
            foreach (var gone in _commands.Keys.Where(id => !live.Contains(id)).ToList()) _commands.Remove(gone);
            try
            {
                if (!Directory.Exists(directory)) return;
                var kept = named.Select(PathOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = _time.GetUtcNow().UtcDateTime - Unnamed;
                foreach (var file in OwnFiles().ToList())
                    if (!kept.Contains(file) && File.GetLastWriteTimeUtc(file) < fresh) TryDelete(file);
            }
            catch (Exception ex) { Say("sweep", $"old files were not looked through ({ex.GetType().Name})"); }
        }
    }

    internal string PathOf(string id) => Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + Extension);

    /// <summary>The saved screens, also half-written ones. The folder may be one the user chose, with files of theirs in it.</summary>
    private IEnumerable<string> OwnFiles() => Directory.EnumerateFiles(directory).Where(f =>
    {
        var name = Path.GetFileName(f);
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Length == 64 + Extension.Length && name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            && name.AsSpan(0, 64).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    });

    /// <summary>
    /// Another server on the same data, or the user, may have deleted a file, or the key: then what was written under it stands
    /// for nothing, and is written again.
    /// </summary>
    private void ForgetWhatIsGoneLocked()
    {
        if (_saved.Count == 0) return;
        KeyLocked();
        foreach (var gone in _saved.Where(s => s.Value.Lines is not null && !File.Exists(PathOf(s.Key))).Select(s => s.Key).ToList()) _saved.Remove(gone);
    }

    private bool MaySaveLocked() => _protector is not null && OnLocked() && !_settingUnreadable && _policy == PolicyAnswer.None;

    private void AskPolicyLocked()
    {
        var was = _policy;
        _policy = policy();
        if (_policy == PolicyAnswer.Off && was != PolicyAnswer.Off) _policySince = Now();
        if (_policy == PolicyAnswer.Unreadable) Say("policy", $"the administrator's setting {PolicyValue} cannot be read, so nothing is saved");
    }

    /// <summary>Another server on the same data may have turned it off, and the key went with that.</summary>
    private void AskAgainLocked()
    {
        if (!_onIsKeptHere) _on = null;
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
    }

    private bool OnLocked()
    {
        if (_on is { } known) return known;
        try
        {
            var setting = File.Exists(settingsPath)
                ? JsonSerializer.Deserialize<Setting>(File.ReadAllText(settingsPath)) ?? throw new JsonException("no setting") : null;
            if (setting?.Own is { Length: > 0 } own) (_own, _ownAt) = (own, setting.OwnAt);
            // A file without a name was written on this computer, by hand.
            (_on, _by, _at, _here, _chosen, _settingUnreadable) = (setting?.On ?? true, setting?.By is { Length: > 0 } by ? by : _own,
                Math.Max(setting?.At ?? 0, 0), Math.Max(setting?.Here ?? 0, Timeless), setting is not null, false);
        }
        catch (Exception ex)
        {
            // It may say off. Asked again next time.
            _settingUnreadable = true;
            Say("setting", $"the setting cannot be read ({ex.GetType().Name}), so nothing is saved");
            return false;
        }
        return _on.Value;
    }

    private byte[]? KeyLocked()
    {
        if (_key is not null) return _key;
        try
        {
            PrivateDirectory.Ensure(directory);
            byte[] key;
            // Two servers on the same data: one makes the key, and the other reads it.
            using (Hold()) key = _protector!.LoadOrCreateKey(directory);
            if (key.Length != 32) throw new CryptographicException("not a 256-bit key");
            _keyFailed = false;
            var which = SHA256.HashData(key);
            if (_savedUnder is { } before && !before.AsSpan().SequenceEqual(which)) _saved.Clear();
            _savedUnder = which;
            return _key = key;
        }
        catch (Exception ex)
        {
            _keyFailed = true;
            Say("key", $"the key cannot be opened ({ex.GetType().Name}), so nothing is saved");
            return null;
        }
    }

    private FileStream? TryHold()
    {
        try { return Hold(); }
        catch (Exception ex)
        {
            Say("hold", $"the setting could not be held for a change ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>No other server on the same data makes a key or changes the setting meanwhile.</summary>
    private FileStream Hold()
    {
        // Beside the setting: the folder of the screens is emptied when they are turned off.
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(settingsPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
            catch (IOException) when (sw.Elapsed < LockWait) { Thread.Sleep(20); }
        }
    }

    private void DeleteAllLocked()
    {
        _saved.Clear();
        _commands.Clear();
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        _key = null;
        _keyFailed = false;
        try { _protector?.DeleteKey(directory); }
        catch (Exception ex) { Say("clear", $"the key was not deleted ({ex.GetType().Name})"); }
        try
        {
            if (!Directory.Exists(directory)) return;
            // Only what this store wrote.
            foreach (var file in OwnFiles().ToList()) TryDelete(file);
            foreach (var name in new[] { KeyFileName, KeyFileName + ".tmp" }) TryDelete(Path.Combine(directory, name));
        }
        catch (Exception ex) { Say("clear", $"the saved screens were not all deleted ({ex.GetType().Name})"); }
    }

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { /* nothing was ever saved */ }
        catch (Exception ex) { Say("delete", $"a file was not deleted ({ex.GetType().Name}); the next pass tries again"); }
    }

    /// <summary>Once a server: a pass comes every minute.</summary>
    private void Say(string about, string what)
    {
        if (_said.Add(about)) ServerLog.Log("restart-screens: " + what);
    }

    private static void WriteThrough(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    /// <summary>magic, nonce, tag, text; bound to the terminal, so one file cannot stand in for another.</summary>
    private static byte[] Seal(byte[] key, string id, string text)
    {
        var plain = Encoding.UTF8.GetBytes(text);
        var file = new byte[Magic.Length + NonceBytes + TagBytes + plain.Length];
        Magic.CopyTo(file, 0);
        var nonce = file.AsSpan(Magic.Length, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Encrypt(nonce, plain, file.AsSpan(Magic.Length + NonceBytes + TagBytes), file.AsSpan(Magic.Length + NonceBytes, TagBytes), Bound(id));
        CryptographicOperations.ZeroMemory(plain);
        return file;
    }

    private static string Open(byte[] key, string id, byte[] file)
    {
        const int head = 4 + NonceBytes + TagBytes;
        if (file.Length < head || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new CryptographicException("not a saved screen");
        var plain = new byte[file.Length - head];
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Decrypt(file.AsSpan(Magic.Length, NonceBytes), file.AsSpan(head), file.AsSpan(Magic.Length + NonceBytes, TagBytes), plain, Bound(id));
        var text = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return text;
    }

    private static byte[] Bound(string id) => [.. Magic, .. Encoding.UTF8.GetBytes(id)];
}
