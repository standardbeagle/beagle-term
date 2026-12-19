using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A remembered SSH login password: kept only when the person ticks Remember and the login works,
/// kept under a scope no host is ever lent, and offered back to the first attempt of that login only.
/// </summary>
public class SshLoginPasswordsTests
{
    private const string Key = "testuser@box.lan:2222";

    [Fact]
    public void TheSecretIsNamedAndScopedForTheLoginItself()
    {
        var name = SshLoginPasswords.SecretName(Key);
        Assert.Matches("^SSH_PASSWORD_TESTUSER_BOX_LAN_2222_[0-9A-F]{6}$", name);
        Assert.Equal("host:ssh-login:testuser@box.lan:2222", SshLoginPasswords.Scope(Key));
        // Keys that fold to the same letters still get their own secret.
        Assert.NotEqual(name, SshLoginPasswords.SecretName("testuser@box-lan:2222"));
        // The case of a host name does not make a second secret.
        Assert.Equal(name, SshLoginPasswords.SecretName("testuser@BOX.lan:2222"));
        Assert.True(SshLoginPasswords.SecretName(new string('a', 400) + "@h:22").Length <= 128);
    }

    [Fact]
    public async Task NothingIsSaved_UnlessThePersonTickedRemember_AndTheLoginWorked()
    {
        var vault = new ScriptBridge();
        vault.On("secret.put", "{}");
        var session = new SshLoginPasswordSession(Key, _ => Task.FromResult<ISessionBridge>(vault));

        session.Answered(new CredentialAnswer("typed", Remember: false));
        await session.CommitAsync(CancellationToken.None);
        Assert.DoesNotContain(vault.Requests, r => r.Method == "secret.put");

        // Ticked on the first answer, but the login took a second, unticked one: the second is the
        // password that worked, and it was not to be remembered.
        session.Answered(new CredentialAnswer("wrong", Remember: true));
        session.Answered(new CredentialAnswer("right", Remember: false));
        await session.CommitAsync(CancellationToken.None);
        Assert.DoesNotContain(vault.Requests, r => r.Method == "secret.put");

        session.Answered(new CredentialAnswer("right", Remember: true));
        await session.CommitAsync(CancellationToken.None);
        var put = Assert.Single(vault.Requests, r => r.Method == "secret.put");
        using var p = JsonDocument.Parse(put.Params);
        Assert.Equal("right", p.RootElement.GetProperty("value").GetString());
        Assert.Equal("on-request", p.RootElement.GetProperty("delivery").GetString());
        Assert.Equal(SshLoginPasswords.Scope(Key), Assert.Single(p.RootElement.GetProperty("scopes").EnumerateArray()).GetString());
        Assert.False(session.HasPending);
    }

    [Fact]
    public async Task ASavedPasswordIsRecalledForItsLogin_AndAVaultThatCannotAnswerMeansAsking()
    {
        var vault = new ScriptBridge();
        vault.On("secret.credential", """{"value":"saved-pw"}""");
        var session = new SshLoginPasswordSession(Key, _ => Task.FromResult<ISessionBridge>(vault));
        Assert.Equal("saved-pw", await session.RecallAsync(CancellationToken.None));
        Assert.True(session.SavedPasswordTried);
        var asked = Assert.Single(vault.Requests, r => r.Method == "secret.credential");
        Assert.Contains("ssh-login:" + Key, asked.Params);

        var none = new SshLoginPasswordSession(Key, _ => Task.FromResult<ISessionBridge>(new ScriptBridge()));
        Assert.Null(await none.RecallAsync(CancellationToken.None));
        Assert.False(none.SavedPasswordTried);

        var broken = new SshLoginPasswordSession(Key, _ => throw new IOException("no daemon"));
        Assert.Null(await broken.RecallAsync(CancellationToken.None));
    }

    [Fact]
    public void APromptAfterTheSavedPasswordSaysItWasRefused()
    {
        Assert.Equal("Password for me@box:", SshLoginPasswords.PromptFor("me@box", savedPasswordRefused: false));
        Assert.StartsWith("The saved password for me@box was not accepted.", SshLoginPasswords.PromptFor("me@box", savedPasswordRefused: true));
    }

    // ---- the dialog's answer ----

    private sealed class RecordingTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public ConcurrentQueue<JsonDocument> Sent { get; } = new();
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message));
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public JsonElement? Asked() => Sent
            .Select(d => d.RootElement)
            .Where(r => r.GetProperty("type").GetString() == "auth:required")
            .Select(r => (JsonElement?)r.GetProperty("payload"))
            .LastOrDefault();
    }

    private static async Task<JsonElement> WaitAskedAsync(RecordingTransport transport)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            if (transport.Asked() is { } asked) return asked;
            await Task.Delay(10);
        }
        throw new TimeoutException("auth:required was never sent");
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)] // ticked on a question that did not offer it: never reported
    public async Task TheDialogSaysWhetherRememberWasTicked(bool offered, bool ticked, bool remembered)
    {
        var transport = new RecordingTransport();
        var service = new CredentialPromptService(new MessageSender(transport, new JsonSerializerOptions()), new CredentialPromptState());
        var asking = service.AskAsync(new CredentialQuestion("Password for me@box:", offered), new CredentialHost(Key, "box"));
        var asked = await WaitAskedAsync(transport);
        Assert.Equal(offered, asked.GetProperty("offerRemember").GetBoolean());

        service.HandleResponse(asked.GetProperty("requestId").GetString()!, "pw", ticked);
        var answer = await asking.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("pw", answer.Value);
        Assert.Equal(remembered, answer.Remember);
    }

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _log.Enqueue((method, JsonSerializer.Serialize(@params)));
            return Task.FromResult(_answers.TryGetValue(method, out var r)
                ? r
                : new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found")));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }
}
