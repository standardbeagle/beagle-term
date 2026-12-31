using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;

namespace BeagleTerm.App.ClaudeAccounts;

/// <summary>What Settings → Claude accounts holds.</summary>
/// <param name="OpenAt">Percent used at which the sign-in page opens by itself; null (the default): only when the user presses Switch.</param>
/// <param name="OpenOnWordOf">
/// The host whose figures the user had before them when they set <paramref name="OpenAt"/>: only its word opens a page. Any
/// connected host can say what an account has used, and another one saying so must not start sign-ins.
/// </param>
internal sealed record ClaudeAccountSettings(
    [property: JsonPropertyName("accounts")] IReadOnlyList<ClaudeAccountSetting> Accounts,
    [property: JsonPropertyName("openAt")] int? OpenAt = null,
    [property: JsonPropertyName("openOnWordOf")] string? OpenOnWordOf = null);

/// <summary>
/// <c>claude-accounts:*</c> (docs/features/claude-accounts.md): the window's half of switching Claude accounts. It alone
/// sees every connected host and the browser, so it decides which account is running out, which is next, and what switches
/// (<see cref="ClaudeAccountCard.Decide"/>), opens Claude Code's own sign-in page in the right browser profile, and tells the
/// page and the phone. Each host runs its login and says who it is signed in as afterwards.
///
/// <para>The user presses Authorize. Nothing here touches that page once it is open, nor reads anything of the browser's but
/// its profiles' names. A page opens only after a press of Switch, or at <see cref="ClaudeAccountSettings.OpenAt"/> if the user
/// set it; then never over someone at work (<see cref="OutOfTheWay"/>), and once per shortage.</para>
/// </summary>
internal sealed partial class ClaudeAccountSwitcher : IMessageHandler, IDisposable
{
    internal const string PreferenceKey = "claudeAccounts";
    internal const string SignInPage = "https://claude.ai/";
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan HostBudget = TimeSpan.FromSeconds(100);
    /// <summary>The user is at work until the keyboard and mouse have been still this long.</summary>
    internal static readonly TimeSpan OutOfTheWay = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);
    private const int MaxAccounts = 32;

    private sealed class Attempt
    {
        public required ClaudeSwitchTarget Row { get; set; }
        public required IClaudeAccountHost Host { get; set; }
        public ClaudeLoginResponse? Login { get; set; }
        /// <summary>Its link is there and its port held; false when it failed first.</summary>
        public Task<bool> Prepared { get; set; } = Task.FromResult(false);
        /// <summary>The user asked for the page of a login that waits as ready.</summary>
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProfileBrowser Browser { get; init; } = null!;
        public ClaudeAccountSetting To { get; init; } = null!;
    }

    private readonly MessageSender _sender;
    private readonly Func<IReadOnlyList<IClaudeAccountHost>> _hosts;
    private readonly IProfileBrowsers _browsers;
    private readonly Func<string?> _load;
    private readonly Action<string> _save;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly object _lock = new();
    private ITimer? _timer;

    private ClaudeAccountSettings _settings;
    private ClaudeUsageResponse _usage = new(false, 0, [], null, null);
    private List<ClaudeHostState> _states = [];
    private Dictionary<string, string> _errors = [];
    private string? _usageHost;
    private ClaudeAccountCard? _card;
    /// <summary>The switches of the card on screen. While there are any the card is theirs, and a reading does not replace it.</summary>
    private readonly Dictionary<(string, string), Attempt> _attempts = [];
    /// <summary>Pages still to open: one at a time, so Authorize is in the same place each time and a wrong profile stops the rest.</summary>
    private readonly Queue<Attempt> _pages = [];
    private bool _opening;
    private string? _dismissed;
    private string? _openedFor;

    public ClaudeAccountSwitcher(MessageSender sender, Func<IReadOnlyList<IClaudeAccountHost>> hosts, IProfileBrowsers browsers,
        Func<string?> load, Action<string> save, TimeProvider? time = null)
    {
        (_sender, _hosts, _browsers, _load, _save, _time) = (sender, hosts, browsers, load, save, time ?? TimeProvider.System);
        _settings = Read(_load());
    }

    internal static ClaudeAccountSettings Read(string? json)
    {
        try
        {
            if (json is not null && JsonSerializer.Deserialize<ClaudeAccountSettings>(json) is { Accounts: not null } s && Problem(s) is null) return s;
        }
        catch (JsonException) { }
        return new([]);
    }

    /// <summary>Why settings cannot be kept, or null.</summary>
    internal static string? Problem(ClaudeAccountSettings s)
    {
        if (s.Accounts.Count > MaxAccounts) return "Too many accounts";
        if (s.OpenAt is < 1 or > 100) return "The percent to open at is 1 to 100";
        foreach (var a in s.Accounts)
        {
            if (string.IsNullOrWhiteSpace(a.Email) || a.Email.Length > 254) return "Every account needs its email";
            if (a.Threshold is < 1 or > 100) return "The percent to switch at is 1 to 100";
            if (a.Early is { } e && (e < 1 || e >= a.Threshold)) return "The earlier percent is below the one to switch at";
            if (a.HasProfile ? !ChromiumProfiles.IsProfileDir(a.Profile) : a.Browser is not null || a.Profile is not null) return "That is not a browser profile";
        }
        return s.Accounts.GroupBy(a => a.Email, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) ? "An account is listed twice" : null;
    }

    /// <summary>Starts reading now and then. Not done by the constructor: a test drives <see cref="RefreshAsync"/> itself.</summary>
    public void Start() => _timer = _time.CreateTimer(_ => _ = Quietly(() => RefreshAsync(false)), null, TimeSpan.FromSeconds(30), Every);

    public void Dispose()
    {
        _timer?.Dispose();
        _stop.Cancel();
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        RegisterSignIn(register);
        On("claude-accounts:get", async p => { if (True(p, "refresh")) await RefreshAsync(true).ConfigureAwait(false); });
        On("claude-accounts:save", p => { Save(p); return Task.CompletedTask; });
        On("claude-accounts:openProfile", p => { OpenProfile(Text(p, "browser"), Text(p, "profile")); return Task.CompletedTask; });
        On("claude-accounts:createProfile", p => { CreateProfile(Text(p, "email"), Text(p, "browser")); return Task.CompletedTask; });
        On("claude-accounts:switch", p => { Switch(Text(p, "email"), Text(p, "hostKey"), Text(p, "dir")); return Task.CompletedTask; });
        On("claude-accounts:cancel", p => CancelAsync(Text(p, "hostKey"), Text(p, "dir")));
        On("claude-accounts:resume", _ => ResumeAsync());
        On("claude-accounts:close", _ => { Close(); return Task.CompletedTask; });

        void On(string type, Func<JsonElement, Task> act) => register(type, async payload =>
        {
            await HandlerYield.OffReadThread();
            var ids = RequestIds.From(payload);
            try
            {
                await act(payload).ConfigureAwait(false);
                _sender.Reply(type, ids, new Dictionary<string, object?> { ["state"] = Snapshot() });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[ClaudeAccounts] {type} failed: {ex.GetType().Name}");
                _sender.ReplyError(type, ids, ErrorSanitizer.ForClient(ex));
            }
        });
    }

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool True(JsonElement p, string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static async Task Quietly(Func<Task> act)
    {
        try { await act().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLog.Log($"[ClaudeAccounts] {ex.GetType().Name}"); }
    }

    // --- bctl claude ---------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>window.call {domain:"window", cmd:"claude.*"}</c>, <c>bctl claude</c>: from a terminal, so possibly an agent. It reads the
    /// accounts, sets an account's profile, and puts the card up again. It never starts a sign-in or opens a page: the user presses.
    /// </summary>
    internal async Task<WindowHub.Answer> AnswerAsync(string cmd, JsonElement? args)
    {
        var p = args ?? default;
        try
        {
            switch (cmd)
            {
                case "claude.accounts":
                    await RefreshForATerminalAsync().ConfigureAwait(false);
                    break;
                case "claude.profile":
                    SetProfile(Text(p, "email"), Text(p, "browser"), Text(p, "profile"));
                    break;
                case "claude.card":
                    lock (_lock) _dismissed = null;
                    await RefreshForATerminalAsync().ConfigureAwait(false);
                    Changed();
                    break;
                default: return new(false, null, "unsupported", null);
            }
            return new(true, JsonSerializer.SerializeToElement(ForATerminal()), null, null);
        }
        catch (ClaudeAccountsException ex) { return new(false, null, "invalid", ex.Message); }
    }

    /// <summary>However often terminals ask, the hosts are read once in a while: whoever asks meanwhile gets that reading.</summary>
    private Task RefreshForATerminalAsync()
    {
        lock (_lock)
        {
            if (_forTerminals is { IsCompleted: false } || (_forTerminals is not null && _time.GetUtcNow() - _forTerminalsAt < TimeSpan.FromSeconds(30))) return _forTerminals;
            _forTerminalsAt = _time.GetUtcNow();
            return _forTerminals = Task.Run(() => RefreshAsync(true));
        }
    }

    private Task? _forTerminals;
    private DateTimeOffset _forTerminalsAt;

    /// <summary>The accounts, their use and the profile chosen for each. Not where they are signed in, nor the browser's other profiles.</summary>
    private object ForATerminal()
    {
        var browsers = _browsers.Installed().ToDictionary(b => b.Id);
        lock (_lock)
            return new
            {
                accounts = _usage.Accounts.Select(a => a.Email).Concat(_settings.Accounts.Select(a => a.Email)).Distinct(StringComparer.OrdinalIgnoreCase).Select(email =>
                {
                    var set = ClaudeAccountCard.SettingOf(_settings.Accounts, email);
                    var name = set.HasProfile && browsers.TryGetValue(set.Browser!, out var b)
                        ? $"{b.Label} {_browsers.Profiles(b).FirstOrDefault(p => p.Dir == set.Profile)?.Name ?? set.Profile}" : null;
                    return new { email, usedPct = _usage.Accounts.Where(u => ClaudeAccountCard.Same(u.Email, email)).Select(u => (double?)ClaudeAccountCard.Fullest(u).Used).FirstOrDefault(), profile = name };
                }).ToList(),
                card = Shown() is { } c ? new { email = c.Email } : null,
            };
    }

    /// <summary>
    /// By the profile's folder or the name its browser shows; it must name one. Only for an account that has none: pointing one
    /// at another profile decides who a folder is signed in as, and is the user's to change in Settings.
    /// </summary>
    private void SetProfile(string? email, string? browser, string? profile)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(profile)) throw new ClaudeAccountsException("An account and a profile are needed");
        var hits = _browsers.Installed().Where(b => browser is null || b.Id == browser)
            .SelectMany(b => _browsers.Profiles(b).Where(x => x.Dir == profile || string.Equals(x.Name, profile, StringComparison.OrdinalIgnoreCase)).Select(x => (b.Id, x.Dir))).ToList();
        if (hits.Count != 1) throw new ClaudeAccountsException(hits.Count == 0 ? "No browser profile has that name" : "More than one profile has that name: say which browser, or its folder");
        Change(s => ClaudeAccountCard.SettingOf(s.Accounts, email).HasProfile
            ? throw new ClaudeAccountsException("That account has a profile. The user changes it in Settings, Claude accounts")
            : WithProfile(s, email, hits[0].Id, hits[0].Dir));
    }

    // --- Settings ------------------------------------------------------------------------------------------------

    private void Save(JsonElement p)
    {
        var next = p.TryGetProperty("settings", out var s) ? s.Deserialize<ClaudeAccountSettings>() : null;
        if (next?.Accounts is null) throw new ClaudeAccountsException("The settings are not valid");
        // Whose word opens a page is this backend's to record, when the setting is turned on; the page only shows it.
        Change(was => next with { OpenOnWordOf = next.OpenAt is null ? null : was.OpenAt is null ? _usageHost : was.OpenOnWordOf });
    }

    /// <summary>One change of the settings as they are, so two at once are both kept.</summary>
    private void Change(Func<ClaudeAccountSettings, ClaudeAccountSettings> change)
    {
        lock (_lock)
        {
            var next = change(_settings);
            if (Problem(next) is { } why) throw new ClaudeAccountsException(why);
            _save(JsonSerializer.Serialize(next));
            _settings = next;
            if (_attempts.Count == 0) _card = ClaudeAccountCard.Decide(_usage, _states, next.Accounts, next.OpenAt);
        }
        Changed();
    }

    private static ClaudeAccountSettings WithProfile(ClaudeAccountSettings s, string email, string browser, string profile) => s with
    {
        Accounts = [.. s.Accounts.Where(a => !ClaudeAccountCard.Same(a.Email, email)), ClaudeAccountCard.SettingOf(s.Accounts, email) with { Browser = browser, Profile = profile }],
    };

    private ProfileBrowser BrowserOf(string? id) => _browsers.Installed().FirstOrDefault(b => b.Id == id)
        ?? throw new ClaudeAccountsException("That browser is not installed on this computer");

    /// <summary>Opens claude.ai in a profile, for the user to sign in there themselves.</summary>
    private void OpenProfile(string? browser, string? profile)
    {
        var b = BrowserOf(browser);
        if (!ChromiumProfiles.IsProfileDir(profile)) throw new ClaudeAccountsException("That is not a browser profile");
        OpenIn(b, profile!, SignInPage);
    }

    /// <summary>A new profile for an account: the browser makes it as it opens claude.ai there.</summary>
    private void CreateProfile(string? email, string? browser)
    {
        if (string.IsNullOrWhiteSpace(email)) throw new ClaudeAccountsException("Every account needs its email");
        var b = BrowserOf(browser);
        var dir = _browsers.NewProfileDir(b);
        OpenIn(b, dir, SignInPage);
        Change(s => WithProfile(s, email, b.Id, dir));
    }

    private void OpenIn(ProfileBrowser browser, string profile, string url)
    {
        try { _browsers.Open(browser, profile, url); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ClaudeAccounts] {browser.Id} did not open: {ex.GetType().Name}");
            throw new ClaudeAccountsException($"{browser.Label} could not be opened");
        }
    }

    // --- Reading the hosts ---------------------------------------------------------------------------------------

    /// <summary>
    /// Asks ai-usage, then (when an account is at its percent, or <paramref name="all"/>) every host who is signed in where.
    /// </summary>
    internal async Task RefreshAsync(bool all)
    {
        await _refreshing.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var hosts = _hosts();
            var usage = await UsageAsync(hosts).ConfigureAwait(false);
            ClaudeAccountSettings settings;
            lock (_lock) settings = _settings;
            var low = usage.Accounts.Any(a => ClaudeAccountCard.SettingOf(settings.Accounts, a.Email) is var s
                && ClaudeAccountCard.Fullest(a).Used >= Math.Min(s.Early ?? 100, Math.Min(s.Threshold, settings.OpenAt ?? 100)));
            var asked = all || low ? await Task.WhenAll(hosts.Select(h => StateAsync(h, all))).ConfigureAwait(false) : [];
            lock (_lock)
            {
                _usage = usage;
                if (all || low)
                {
                    _states = [.. asked.Where(a => a.State is not null).Select(a => a.State!)];
                    _errors = asked.Where(a => a.Error is not null).ToDictionary(a => a.Host.Key, a => a.Error!);
                }
                var decided = low ? ClaudeAccountCard.Decide(usage, _states, settings.Accounts, settings.OpenAt) : null;
                // A finished switch stays on screen until it is closed, but never in the way of another account running out.
                var finished = _attempts.Values.All(a => !Busy(a.Row.Status));
                if (_attempts.Count == 0 || (finished && decided is not null && !ClaudeAccountCard.Same(decided.Email, _card?.Email)))
                {
                    _attempts.Clear();
                    _card = decided;
                }
            }
        }
        finally { _refreshing.Release(); }
        Changed();
        OpenByItself();
        await AnnounceAsync().ConfigureAwait(false);
    }

    private async Task<ClaudeUsageResponse> UsageAsync(IReadOnlyList<IClaudeAccountHost> hosts)
    {
        // The host that answered last time first: ai-usage reads every machine it is set up for, so one host's answer is enough.
        foreach (var h in hosts.OrderByDescending(h => h.Key == _usageHost))
        {
            using var budget = Budget();
            try
            {
                var u = await h.UsageAsync(budget.Token).ConfigureAwait(false);
                if (!u.Available) continue;
                _usageHost = h.Key;
                return u with { Accounts = [.. u.Accounts.Where(a => a.Email is { Length: <= 254 }).Take(MaxAccounts).Select(a => a with { Windows = [.. a.Windows.Take(16)] })] };
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested) { DiagnosticLog.Log($"[ClaudeAccounts] usage from {h.Key}: {ex.GetType().Name}"); }
        }
        return new(false, 0, [], null, null);
    }

    private async Task<(IClaudeAccountHost Host, ClaudeHostState? State, string? Error)> StateAsync(IClaudeAccountHost host, bool fresh)
    {
        using var budget = Budget();
        try
        {
            var s = await host.StateAsync(fresh, budget.Token).ConfigureAwait(false);
            return s.ClaudeInstalled ? (host, new(host.Key, host.Label, Bounded(s.Folders)), null) : (host, null, null);
        }
        catch (ClaudeAccountsException ex) { return (host, null, ex.Message); }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[ClaudeAccounts] state from {host.Key}: {ex.GetType().Name}");
            return (host, null, "The host could not be asked");
        }
    }

    /// <summary>As much of a host's answer as is looked at.</summary>
    private static IReadOnlyList<ClaudeAccountFolder> Bounded(IReadOnlyList<ClaudeAccountFolder> folders) =>
        [.. folders.Where(f => f.Dir is { Length: <= 1024 } && f.Name is { Length: <= 256 } && f.Email is null or { Length: <= 254 }).DistinctBy(f => f.Dir).Take(32)
            .Select(f => f with { Sessions = [.. f.Sessions.Where(s => s.ProcessId is null or { Length: <= 128 } && s.Name is null or { Length: <= 256 }).Take(64)] })];

    private CancellationTokenSource Budget()
    {
        var c = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        c.CancelAfter(HostBudget);
        return c;
    }

    // --- Switching -----------------------------------------------------------------------------------------------

    /// <summary>The notice's button was pressed, on whichever device: the same as the card's.</summary>
    internal void SwitchRequested() => _ = Quietly(async () =>
    {
        bool known;
        lock (_lock) known = _card is not null;
        if (!known) await RefreshAsync(false).ConfigureAwait(false);
        lock (_lock) _dismissed = null;
        try { Switch(null, null, null); }
        catch (ClaudeAccountsException ex) { _sender.Send("claude-accounts:refused", new { message = ErrorSanitizer.ForClient(ex) }); }
        Changed();
    });

    /// <summary>
    /// Signs in the card's folders as <paramref name="email"/> (null: the card's suggestion): one folder when named, else every
    /// one with Claude running. Every login starts at once; their pages open in turn (<see cref="OpenPagesAsync"/>). Pressed
    /// again for a folder whose page is ready or was lost, it opens that page.
    /// </summary>
    private void Switch(string? email, string? hostKey, string? dir, bool byItself = false)
    {
        List<Attempt> start = [];
        Attempt? again = null;
        lock (_lock)
        {
            var card = _card ?? throw new ClaudeAccountsException("No account needs switching now");
            var name = email ?? card.Next?.Email ?? throw new ClaudeAccountsException("No other account has room");
            if (ClaudeAccountCard.Same(name, card.Email)) throw new ClaudeAccountsException("That account is the one running out");
            var to = ClaudeAccountCard.SettingOf(_settings.Accounts, name);
            if (!to.HasProfile) throw new ClaudeAccountsException($"Choose a browser profile for {name} first, in Settings, Claude accounts");
            var browser = BrowserOf(to.Browser);
            var hosts = _hosts();
            foreach (var t in card.Targets.Where(t => hostKey is null ? t.Required : t.HostKey == hostKey && t.Dir == dir))
            {
                var known = _attempts.GetValueOrDefault(t.Key);
                if (known?.Row.Status is ClaudeSwitchStatus.Ready or ClaudeSwitchStatus.Waiting) again ??= known;
                if (known is not null && (Busy(known.Row.Status) || known.Row.Status == ClaudeLoginOutcomes.Verified)) continue;
                if (hosts.FirstOrDefault(h => h.Key == t.HostKey) is not { } host) continue;
                var a = new Attempt { Host = host, Browser = browser, To = to, Row = t with { Status = ClaudeSwitchStatus.Starting, Detail = null } };
                _attempts[t.Key] = a;
                start.Add(a);
            }
            if (start.Count == 0 && again is null) throw new ClaudeAccountsException("Nothing to switch: the host is not connected, or it is done");
            // Kept as chosen: a later reading may suggest another, and the rows say who they are being signed in as.
            if (!ClaudeAccountCard.Same(card.Next?.Email, name))
                _card = card with { Next = _usage.Accounts.FirstOrDefault(u => ClaudeAccountCard.Same(u.Email, name)) is { } u ? ClaudeAccountCard.NextOf(u, false) : new(name, null, null, null, false) };
            foreach (var a in start)
            {
                a.Prepared = Task.Run(() => PrepareAsync(a));
                _pages.Enqueue(a);
            }
            if (start.Count > 0 && !_opening)
            {
                _opening = true;
                _ = Quietly(() => OpenPagesAsync(byItself));
            }
        }
        if (again is not null && !byItself)
        {
            if (again.Row.Status == ClaudeSwitchStatus.Ready) again.Go.TrySetResult();
            else OpenIn(again.Browser, again.To.Profile!, again.Login!.Url);
        }
        Changed();
    }

    private static bool Busy(string status) =>
        status is ClaudeSwitchStatus.Starting or ClaudeSwitchStatus.Next or ClaudeSwitchStatus.Ready or ClaudeSwitchStatus.Waiting;

    /// <summary>Starts the login, takes its link and holds the port its page returns to.</summary>
    private async Task<bool> PrepareAsync(Attempt a)
    {
        try
        {
            a.Login = await a.Host.LoginAsync(a.Row.Dir, a.To.Email, _stop.Token).ConfigureAwait(false);
            // The host checked it too, but it is opened here, where the user is signed in.
            if (ClaudeSignInLink.CallbackPort(a.Login.Url) != a.Login.Port)
            {
                await Quietly(() => a.Host.LoginCancelAsync(a.Login.LoginId, _stop.Token)).ConfigureAwait(false);
                Set(a, ClaudeLoginOutcomes.Failed, "The host sent something other than Claude's sign-in page, so it was not opened");
                return false;
            }
            var why = a.Host.HoldPort(a.Login.Port, a);
            // A login another window started has its page open there, and that window holds the port.
            if (why is null || a.Login.Joined)
            {
                Set(a, ClaudeSwitchStatus.Next, null);
                return true;
            }
            await Quietly(() => a.Host.LoginCancelAsync(a.Login.LoginId, _stop.Token)).ConfigureAwait(false);
            Set(a, ClaudeLoginOutcomes.Failed, why + ". Try again: it will be another port.");
        }
        catch (ClaudeAccountsException ex) { Set(a, ClaudeLoginOutcomes.Failed, ex.Message); }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[ClaudeAccounts] login on {a.Host.Key}: {ex.GetType().Name}");
            Set(a, ClaudeLoginOutcomes.Failed, "The host did not answer");
        }
        return false;
    }

    /// <summary>
    /// The pages, one after the other: the next opens once the host before it has said who it is, in the same browser window.
    /// A page that signed in somebody else means the profile is somebody else's: the rest are not opened.
    /// </summary>
    private async Task OpenPagesAsync(bool byItself)
    {
        while (true)
        {
            Attempt? a;
            lock (_lock)
                if (!_pages.TryDequeue(out a)) { _opening = false; break; }
            if (!await a.Prepared.ConfigureAwait(false)) continue;
            string outcome;
            try { outcome = await PageAsync(a, byItself).ConfigureAwait(false); }
            finally { a.Host.ReleasePort(a.Login!.Port, a); }
            // Once the user pressed, the next pages follow; until then each one looks whether they are at work.
            byItself = byItself && !a.Go.Task.IsCompleted;
            if (outcome != ClaudeLoginOutcomes.WrongAccount) continue;
            List<Attempt> rest;
            lock (_lock) { rest = [.. _pages]; _pages.Clear(); }
            foreach (var r in rest)
                if (await r.Prepared.ConfigureAwait(false))
                {
                    await Quietly(() => r.Host.LoginCancelAsync(r.Login!.LoginId, _stop.Token)).ConfigureAwait(false);
                    r.Host.ReleasePort(r.Login!.Port, r);
                    Set(r, ClaudeLoginOutcomes.Abandoned, "Not opened: that browser profile is signed in as somebody else");
                }
        }
        await RefreshAsync(false).ConfigureAwait(false);
    }

    private async Task<string> PageAsync(Attempt a, bool byItself)
    {
        var login = a.Login!;
        var ended = EndAsync(a, login.LoginId, a.To.Email);
        try
        {
            if (byItself && !login.Joined && !(_browsers.Idle() >= OutOfTheWay))
            {
                Set(a, ClaudeSwitchStatus.Ready, null);
                await Task.WhenAny(a.Go.Task, ended).ConfigureAwait(false);
            }
            if (!ended.IsCompleted)
            {
                if (!login.Joined) OpenIn(a.Browser, a.To.Profile!, login.Url);
                Set(a, ClaudeSwitchStatus.Waiting, null);
            }
            var result = await ended.ConfigureAwait(false);
            if (result.Outcome == ClaudeLoginOutcomes.Verified) await LookForStoppedAsync(a).ConfigureAwait(false);
            Set(a, result.Outcome, result.Email);
            return result.Outcome;
        }
        catch (ClaudeAccountsException ex)
        {
            await Quietly(() => a.Host.LoginCancelAsync(login.LoginId, _stop.Token)).ConfigureAwait(false);
            await Quietly(() => ended).ConfigureAwait(false);
            Set(a, ClaudeLoginOutcomes.Failed, ex.Message);
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[ClaudeAccounts] switch on {a.Host.Key}: {ex.GetType().Name}");
            Set(a, ClaudeLoginOutcomes.Failed, "The host did not answer");
        }
        return ClaudeLoginOutcomes.Failed;
    }

    /// <summary>What has stopped by now: a session may have reached the limit since the card came up.</summary>
    private async Task LookForStoppedAsync(Attempt a)
    {
        var (_, state, _) = await StateAsync(a.Host, false).ConfigureAwait(false);
        if (state?.Folders.FirstOrDefault(f => f.Dir == a.Row.Dir) is not { } now) return;
        lock (_lock) a.Row = a.Row with { Sessions = now.Sessions.Count, Stopped = [.. now.Sessions.Where(s => s.StoppedOnLimit && s.ProcessId is not null)] };
    }

    /// <summary>
    /// How the login ended. A connection that drops meanwhile proves nothing: the login is the host's, so it is asked again
    /// when the host is back, and a host that no longer knows the login still knows who the folder is signed in as.
    /// </summary>
    private async Task<ClaudeLoginResult> EndAsync(Attempt a, string loginId, string email)
    {
        var until = _time.GetUtcNow() + TimeSpan.FromMinutes(12);
        while (true)
        {
            try { return Plain(await a.Host.LoginWaitAsync(loginId, _stop.Token).ConfigureAwait(false), email); }
            catch (Exception ex) when (!_stop.IsCancellationRequested && _time.GetUtcNow() < until)
            {
                DiagnosticLog.Log($"[ClaudeAccounts] waiting on {a.Host.Key}: {ex.GetType().Name}");
            }
            await Task.Delay(RetryEvery, _time, _stop.Token).ConfigureAwait(false);
            if (_hosts().FirstOrDefault(h => h.Key == a.Host.Key) is not { } back) continue;
            a.Host = back;
            var (_, state, _) = await StateAsync(back, true).ConfigureAwait(false);
            if (state?.Folders.FirstOrDefault(f => f.Dir == a.Row.Dir) is not { LoginId: null, Email: { } now }) continue;
            return new(ClaudeAccountCard.Same(now, email) ? ClaudeLoginOutcomes.Verified
                : ClaudeAccountCard.Same(now, a.Row.Replaces) ? ClaudeLoginOutcomes.Failed : ClaudeLoginOutcomes.WrongAccount, now);
        }
    }

    /// <summary>A host's word for how it ended, as one of the words there are; "verified" only with the account asked for beside it.</summary>
    private static ClaudeLoginResult Plain(ClaudeLoginResult r, string asked)
    {
        var email = r.Email is { Length: <= 254 } ? r.Email : null;
        return r.Outcome switch
        {
            ClaudeLoginOutcomes.Verified => new(ClaudeAccountCard.Same(email, asked) ? r.Outcome : ClaudeLoginOutcomes.Failed, email),
            ClaudeLoginOutcomes.WrongAccount or ClaudeLoginOutcomes.Abandoned or ClaudeLoginOutcomes.TimedOut => new(r.Outcome, email),
            _ => new(ClaudeLoginOutcomes.Failed, null),
        };
    }

    private void Set(Attempt a, string status, string? detail)
    {
        lock (_lock) a.Row = a.Row with { Status = status, Detail = detail };
        Changed();
    }

    private async Task CancelAsync(string? hostKey, string? dir)
    {
        Attempt? a;
        lock (_lock) a = _attempts.GetValueOrDefault((hostKey ?? "", dir ?? ""));
        if (a?.Login is { } login) await a.Host.LoginCancelAsync(login.LoginId, _stop.Token).ConfigureAwait(false);
    }

    /// <summary>Resumes the sessions that had stopped, on the folders that were switched and on no other.</summary>
    private async Task ResumeAsync()
    {
        List<Attempt> done;
        lock (_lock) done = [.. _attempts.Values.Where(a => a.Row.Status == ClaudeLoginOutcomes.Verified && a.Row.Stopped.Count > 0)];
        foreach (var a in done)
        {
            await a.Host.ResumeAsync([.. a.Row.Stopped.Select(s => s.ProcessId!)], _stop.Token).ConfigureAwait(false);
            var (_, state, _) = await StateAsync(a.Host, false).ConfigureAwait(false);
            var still = state?.Folders.FirstOrDefault(f => f.Dir == a.Row.Dir)?.Sessions.Where(s => s.StoppedOnLimit).Select(s => s.ProcessId).ToHashSet();
            lock (_lock) a.Row = a.Row with { Stopped = still is null ? [] : [.. a.Row.Stopped.Where(s => still.Contains(s.ProcessId))] };
        }
        Changed();
    }

    /// <summary>The user closed the card: this shortage is not raised again. A sign-in under way goes on, and says so if it is reopened.</summary>
    private void Close()
    {
        lock (_lock)
        {
            _dismissed = _card?.DismissKey;
            foreach (var key in _attempts.Where(kv => !Busy(kv.Value.Row.Status)).Select(kv => kv.Key).ToList())
                _attempts.Remove(key);
        }
        Changed();
        _ = Quietly(AnnounceAsync);
    }

    /// <summary>At the user's own percent, once per shortage. A profile not chosen, or no account with room, leaves it to the card.</summary>
    private void OpenByItself()
    {
        lock (_lock)
        {
            if (_card is not { Next: not null } card || _attempts.Count > 0 || _settings.OpenAt is not { } at || card.UsedPct < at) return;
            if (card.DismissKey == _dismissed || card.DismissKey == _openedFor || _usageHost != _settings.OpenOnWordOf) return;
            _openedFor = card.DismissKey;
        }
        try { Switch(null, null, null, byItself: true); }
        catch (ClaudeAccountsException ex) { DiagnosticLog.Log($"[ClaudeAccounts] not opened by itself: {ex.Message.Length} chars"); }
    }

    // --- Telling -------------------------------------------------------------------------------------------------

    /// <summary>The card with its rows as they are now; null when there is none or the user closed it.</summary>
    private ClaudeAccountCard? Shown() => _card is not { } c || c.DismissKey == _dismissed ? null
        : c with { Targets = [.. c.Targets.Select(t => _attempts.TryGetValue(t.Key, out var a) ? a.Row : t)] };

    internal object Snapshot()
    {
        var browsers = _browsers.Installed().Select(b => new { id = b.Id, label = b.Label, profiles = _browsers.Profiles(b).Select(p => new { dir = p.Dir, name = p.Name }) }).ToList();
        lock (_lock)
        {
            return new
            {
                settings = _settings,
                usageAvailable = _usage.Available,
                usageHost = _usageHost,
                accounts = _usage.Accounts.Select(a => a.Email)
                    .Concat(_states.SelectMany(s => s.Folders).Select(f => f.Email).OfType<string>())
                    .Concat(_settings.Accounts.Select(a => a.Email))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(email =>
                    {
                        var use = _usage.Accounts.FirstOrDefault(u => ClaudeAccountCard.Same(u.Email, email));
                        return new
                        {
                            email, usedPct = use is null ? (double?)null : ClaudeAccountCard.Fullest(use).Used,
                            window = use is null ? null : ClaudeAccountCard.Fullest(use).Window?.Name,
                            resetsAt = use is null ? null : ClaudeAccountCard.Fullest(use).Window?.ResetsAt,
                            places = _states.SelectMany(s => s.Folders.Where(f => ClaudeAccountCard.Same(f.Email, email)).Select(f => new { hostKey = s.Key, host = s.Label, folder = f.Name, sessions = f.Sessions.Count })),
                        };
                    }).ToList(),
                browsers,
                errors = _errors,
                canOpenByItself = OperatingSystem.IsWindows(),
                card = Shown(),
            };
        }
    }

    private void Changed() => _sender.Send("claude-accounts:changed", new { state = Snapshot() });

    /// <summary>The Inbox's and the phone's copy, posted by this computer's own daemon. Gone when the card is, or when all is switched.</summary>
    private async Task AnnounceAsync()
    {
        ClaudeAccountCard? card;
        lock (_lock) card = Shown();
        if (_hosts().FirstOrDefault() is not { } here) return;
        try { await here.AnnounceAsync(NoticeOf(card), _stop.Token).ConfigureAwait(false); }
        catch (ClaudeAccountsException) { }
    }

    internal static (string Title, string Body, string Button)? NoticeOf(ClaudeAccountCard? card)
    {
        var left = card?.Targets.Where(t => t.Required && t.Status != ClaudeLoginOutcomes.Verified).ToList();
        if (card is null || left is null or { Count: 0 } || card.Next is not { } next) return null;
        var stopped = left.SelectMany(t => t.Stopped.Select(s => $"- {s.Name ?? "a session"} on {t.Host}")).ToList();
        var pages = left.Count == 1 ? "page" : $"{left.Count} pages";
        return (card.UsedPct >= 100 ? $"Claude account {card.Email} is used up" : $"Claude account {card.Email} is at {card.UsedPct:0}%",
            $"Switch to {next.Email}: {string.Join(", ", left.Select(t => $"{t.Host} ({t.Sessions} running)"))}.\n\n"
            + (stopped.Count == 0 ? "" : $"Stopped on the limit:\n{string.Join("\n", stopped)}\n\n")
            + $"The button opens the sign-in {pages} in the browser on your computer. Authorize has to be pressed there; it cannot be done from a phone.",
            $"Open the sign-in {pages} on my computer");
    }
}
